using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using RedditMediaDownloader.App.Infrastructure;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;
using RedditMediaDownloader.Web;

namespace RedditMediaDownloader.App.ViewModels;

public enum QueueFilterMode
{
    All,
    Images,
    Galleries,
    Videos,
    Completed,
    Failed,
    Queued
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly SettingsStore _settingsStore = new();
    private readonly DownloadHistoryStore _historyStore = new();
    private readonly WatchlistStore _watchlistStore = new();
    private readonly QueuePersistenceStore _queueStore = new();
    private readonly RedditClient _redditClient = new();
    private readonly MediaDownloaderService _downloader;
    private readonly ThumbnailLoader _thumbnailLoader = new();
    private readonly Dictionary<string, MediaItemViewModel> _itemLookup = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MediaItemViewModel> _archivedFailedItems = [];
    private readonly Queue<MediaItemViewModel> _hydratedThumbRing = new();
    private const int MaxHydratedThumbnails = 450;
    private readonly DispatcherTimer _autoSyncTimer;
    private readonly DispatcherTimer _queueSearchDebounce;
    private readonly DispatcherTimer _librarySearchDebounce;
    private readonly DispatcherTimer _statsCoalesceTimer;
    private bool _pendingQueueViewRefresh;

    private AppSettings _settings;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _libraryLoadCts;
    private PauseTokenSource? _pauseSource;
    private readonly BandwidthThrottler _throttler;

    private int _selectedCount;
    private int _completedCount;
    private int _skippedCount;
    private int _failedCount;
    private bool _suppressSelectionStats;
    private long _loadedLibraryVersion = -1;
    private long _libraryTotalBytes;
    private bool _isLibraryLoading;

    private SourceMode _activeSourceMode = SourceMode.PastedUrls;
    private WorkspaceTab _activeWorkspaceTab = WorkspaceTab.Queue;
    private QueueDisplayMode _displayMode = QueueDisplayMode.List;

    private string _urlsText = string.Empty;
    private int _batchListingLimit = 50;
    private bool _isBatchListingUnlimited;

    private string _subredditInput = string.Empty;
    private string _subredditSearchQuery = string.Empty;
    private RedditSort _subredditSort = RedditSort.Hot;
    private RedditTimeframe _subredditTimeframe = RedditTimeframe.All;
    private int _subredditLimit = 50;
    private bool _isSubredditUnlimited;
    private bool _subredditDeepSweep = true;

    private string _usernameInput = string.Empty;
    private RedditSort _userSort = RedditSort.New;
    private RedditTimeframe _userTimeframe = RedditTimeframe.All;
    private int _userLimit = 50;
    private bool _isUserUnlimited;
    private bool _userDeepSweep = true;

    private PersonalFeedKind _selectedPersonalFeed = PersonalFeedKind.Saved;
    private string? _selectedSubscribedSubreddit;
    private RedditMultiredditInfo? _selectedMultireddit;
    private RedditSort _personalSort = RedditSort.Hot;
    private RedditTimeframe _personalTimeframe = RedditTimeframe.All;
    private int _personalLimit = 100;
    private bool _isPersonalUnlimited;

    private bool _includeImages = true;
    private bool _includeGalleries = true;
    private bool _includeVideos = true;
    private NsfwFilter _nsfwFilter = NsfwFilter.All;

    private string _minScoreText = string.Empty;
    private string _maxAgeDaysText = string.Empty;
    private string _minWidthText = string.Empty;
    private string _minHeightText = string.Empty;
    private OrientationFilter _selectedOrientation = OrientationFilter.Any;
    private string _includeKeywords = string.Empty;
    private string _excludeKeywords = string.Empty;
    private string _flairFilter = string.Empty;

    private string _outputDirectory = string.Empty;
    private FolderOrganization _folderOrganization = FolderOrganization.SmartBySource;
    private bool _putGalleriesInOwnFolder = true;
    private bool _groupUserDownloadsInUserFolder = true;
    private int _maxConcurrency = 4;
    private bool _skipExisting = true;

    private bool _isBusy;
    private bool _isPaused;
    private string _statusMessage = "Ready — paste Reddit URLs, pick a subreddit, enter a user, or browse your Offline Library.";
    private string _telemetryText = string.Empty;
    private double _overallProgress;
    private bool _isIndeterminateProgress;

    private bool _isFfmpegAvailable;
    private string _ffmpegBadgeText = "FFmpeg: Checking...";
    private string _ffmpegTooltip = string.Empty;

    private bool _isClipboardWatcherEnabled;
    private int _watchlistCount;

    private string _queueSearchText = string.Empty;
    private QueueFilterMode _selectedQueueFilter = QueueFilterMode.All;

    private string _librarySearchText = string.Empty;
    private string _selectedLibrarySubreddit = "All Subreddits";
    private string _librarySummaryText = "0 saved files";

    private bool _isLogExpanded;

    private DesktopWebBridge? _webBridge;
    private WebUiHost? _webHost;
    private bool _isWebUiRunning;
    private string _webUiBadgeText = "Web: Off";
    private string _webUiTooltip = "Built-in Web UI is off — enable in Settings to access from phone/tablet/LAN";
    private string? _webUiPrimaryUrl;

    public event Action<string, string>? NotificationRequested;
    public event Action<bool>? ClipboardWatcherToggled;
    public event Action<WebBridgeEvent>? WebEventEmitted;

    public MainViewModel()
    {
        _settings = _settingsStore.Load();
        var imageProcessor = new WicImageProcessor(() => _settings.FfmpegPath);
        _downloader = new MediaDownloaderService(_historyStore, imageProcessor);
        _throttler = new BandwidthThrottler(_settings.MaxBandwidthKBps);

        // Apply loaded settings
        _outputDirectory = _settings.OutputDirectory;
        _folderOrganization = _settings.FolderOrganization;
        _putGalleriesInOwnFolder = _settings.PutGalleriesInOwnFolder;
        _groupUserDownloadsInUserFolder = _settings.GroupUserDownloadsInUserFolder;
        _maxConcurrency = Math.Clamp(_settings.MaxConcurrency, 1, 8);
        _skipExisting = _settings.SkipExisting;
        _includeImages = _settings.IncludeImages;
        _includeGalleries = _settings.IncludeGalleries;
        _includeVideos = _settings.IncludeVideos;
        _nsfwFilter = _settings.NsfwFilter;
        _minScoreText = _settings.MinScore?.ToString() ?? string.Empty;
        _maxAgeDaysText = _settings.MaxAgeDays?.ToString() ?? string.Empty;
        _minWidthText = _settings.MinWidth?.ToString() ?? string.Empty;
        _minHeightText = _settings.MinHeight?.ToString() ?? string.Empty;
        _selectedOrientation = _settings.OrientationFilter;
        _includeKeywords = _settings.IncludeKeywords;
        _excludeKeywords = _settings.ExcludeKeywords;
        _flairFilter = _settings.FlairFilter;
        _subredditLimit = Math.Clamp(_settings.DefaultPostLimit, 1, 100000);
        _userLimit = Math.Clamp(_settings.DefaultPostLimit, 1, 100000);
        _batchListingLimit = Math.Clamp(_settings.DefaultPostLimit, 1, 100000);

        QueueView = CollectionViewSource.GetDefaultView(Queue);
        QueueView.Filter = FilterQueueItem;

        LibraryView = CollectionViewSource.GetDefaultView(LibraryItems);
        LibraryView.Filter = FilterLibraryItem;

        ScanCommand = new AsyncRelayCommand(ScanOnlyAsync, () => !IsBusy);
        FetchAndDownloadCommand = new AsyncRelayCommand(FetchAndDownloadAsync, () => !IsBusy);
        DownloadSelectedCommand = new AsyncRelayCommand(DownloadSelectedAsync, () => !IsBusy && SelectedCount > 0);
        RetryFailedCommand = new AsyncRelayCommand(RetryFailedAsync, () => !IsBusy && FailedCount > 0);
        SyncWatchlistCommand = new AsyncRelayCommand(() => SyncWatchlistAsync(isScheduled: false), () => !IsBusy && WatchlistCount > 0);
        PauseResumeCommand = new RelayCommand(TogglePauseResume, () => IsBusy);
        CancelCommand = new RelayCommand(CancelCurrentOperation, () => IsBusy);

        PasteClipboardCommand = new RelayCommand(PasteFromClipboard, () => !IsBusy);
        ClearUrlsCommand = new RelayCommand(() => UrlsText = string.Empty, () => !IsBusy && !string.IsNullOrEmpty(UrlsText));

        AddCurrentToWatchlistCommand = new RelayCommand(AddCurrentSourceToWatchlist, CanAddCurrentToWatchlist);
        ToggleClipboardWatcherCommand = new RelayCommand(() => IsClipboardWatcherEnabled = !IsClipboardWatcherEnabled);
        RefreshPersonalListsCommand = new AsyncRelayCommand(RefreshPersonalListsAsync, () => !IsBusy && IsSignedInUser);

        SelectAllCommand = new RelayCommand(() => SetSelectionAll(true), () => Queue.Count > 0);
        SelectNoneCommand = new RelayCommand(() => SetSelectionAll(false), () => Queue.Count > 0);
        ClearCompletedCommand = new RelayCommand(ClearCompleted, () => !IsBusy && (CompletedCount > 0 || SkippedCount > 0));
        ClearFailedCommand = new RelayCommand(ClearFailed, () => !IsBusy && FailedCount > 0);
        ClearQueueCommand = new RelayCommand(ClearQueue, () => !IsBusy && (Queue.Count > 0 || _archivedFailedItems.Count > 0));

        RefreshLibraryCommand = new AsyncRelayCommand(() => RefreshOfflineLibraryAsync(force: true));
        PruneLibraryCommand = new AsyncRelayCommand(PruneOfflineLibraryAsync, () => !_isLibraryLoading);

        BrowseOutputFolderCommand = new RelayCommand(BrowseOutputFolder, () => !IsBusy);
        OpenOutputFolderCommand = new RelayCommand(OpenOutputFolder);
        ClearLogCommand = new RelayCommand(() => LogEntries.Clear());
        SetLimitPresetCommand = new RelayCommand(ApplyLimitPreset);
        ApplyWallpaperPresetCommand = new RelayCommand(ApplyWallpaperPreset);
        ClearSmartFiltersCommand = new RelayCommand(ClearSmartFilters);

        _queueSearchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _queueSearchDebounce.Tick += (_, _) =>
        {
            _queueSearchDebounce.Stop();
            QueueView.Refresh();
        };

        _librarySearchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _librarySearchDebounce.Tick += (_, _) =>
        {
            _librarySearchDebounce.Stop();
            LibraryView.Refresh();
        };

        _statsCoalesceTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
        _statsCoalesceTimer.Tick += (_, _) =>
        {
            _statsCoalesceTimer.Stop();
            RefreshStats();
            if (_pendingQueueViewRefresh)
            {
                _pendingQueueViewRefresh = false;
                QueueView.Refresh();
            }
        };

        _autoSyncTimer = new DispatcherTimer();
        _autoSyncTimer.Tick += AutoSyncTimer_Tick;
        ConfigureAutoSyncTimer();

        RefreshWatchlistCount();
        RestorePendingQueueIfEnabled();
        LibrarySummaryText = $"{_historyStore.Count:N0} saved in index — open Downloaded Library to browse";

        AppendLog("Reddit Media Downloader v3.4.1 initialized.");
        _ = Task.Run(() => MediaDownloaderService.SweepStaleStagingFiles());
        _ = RefreshFfmpegStatusAsync();
        if (IsSignedInUser)
            _ = RefreshPersonalListsAsync();
        _ = SyncWebServerStateAsync();
    }

    public RangeObservableCollection<MediaItemViewModel> Queue { get; } = [];
    public ICollectionView QueueView { get; }
    public RangeObservableCollection<MediaItemViewModel> LibraryItems { get; } = [];
    public ICollectionView LibraryView { get; }
    public RangeObservableCollection<string> LibrarySubreddits { get; } = ["All Subreddits"];
    public ObservableCollection<string> LogEntries { get; } = [];
    public ObservableCollection<string> SubscribedSubreddits { get; } = [];
    public ObservableCollection<RedditMultiredditInfo> Multireddits { get; } = [];

    public IReadOnlyList<RedditSort> SubredditSortOptions { get; } =
        [RedditSort.Hot, RedditSort.New, RedditSort.Top, RedditSort.Rising];

    public IReadOnlyList<RedditSort> UserSortOptions { get; } =
        [RedditSort.New, RedditSort.Hot, RedditSort.Top];

    public IReadOnlyList<RedditTimeframe> TimeframeOptions { get; } =
        [RedditTimeframe.All, RedditTimeframe.Year, RedditTimeframe.Month, RedditTimeframe.Week, RedditTimeframe.Day, RedditTimeframe.Hour];

    public IReadOnlyList<PersonalFeedKind> PersonalFeedOptions { get; } =
        [PersonalFeedKind.Saved, PersonalFeedKind.Upvoted, PersonalFeedKind.SubscribedSubreddit, PersonalFeedKind.Multireddit];

    public IReadOnlyList<NsfwFilter> NsfwFilterOptions { get; } =
        [NsfwFilter.All, NsfwFilter.SfwOnly, NsfwFilter.NsfwOnly];

    public IReadOnlyList<OrientationFilter> OrientationOptions { get; } =
        [OrientationFilter.Any, OrientationFilter.Landscape, OrientationFilter.Portrait, OrientationFilter.Square];

    public IReadOnlyList<FolderOrganization> OrganizationOptions { get; } =
        [FolderOrganization.SmartBySource, FolderOrganization.BySubreddit, FolderOrganization.ByAuthor, FolderOrganization.Flat, FolderOrganization.CustomTemplate];

    public AppSettings Settings => _settings;
    public DownloadHistoryStore HistoryStore => _historyStore;
    public WatchlistStore WatchlistStore => _watchlistStore;
    public RedditClient RedditClient => _redditClient;
    public ThumbnailLoader ThumbnailLoader => _thumbnailLoader;

    public WorkspaceTab ActiveWorkspaceTab
    {
        get => _activeWorkspaceTab;
        set
        {
            if (SetProperty(ref _activeWorkspaceTab, value) && value == WorkspaceTab.Library)
                _ = RefreshOfflineLibraryAsync(force: false);
        }
    }

    public QueueDisplayMode DisplayMode
    {
        get => _displayMode;
        set
        {
            if (SetProperty(ref _displayMode, value))
            {
                OnPropertyChanged(nameof(IsListMode));
                OnPropertyChanged(nameof(IsGridMode));
            }
        }
    }

    public bool IsListMode => DisplayMode == QueueDisplayMode.List;
    public bool IsGridMode => DisplayMode == QueueDisplayMode.Grid;

    public SourceMode ActiveSourceMode
    {
        get => _activeSourceMode;
        set
        {
            if (SetProperty(ref _activeSourceMode, value))
                AddCurrentToWatchlistCommand.RaiseCanExecuteChanged();
        }
    }

    public string UrlsText
    {
        get => _urlsText;
        set
        {
            if (SetProperty(ref _urlsText, value))
                ClearUrlsCommand.RaiseCanExecuteChanged();
        }
    }

    public int BatchListingLimit
    {
        get => _batchListingLimit;
        set => SetProperty(ref _batchListingLimit, Math.Clamp(value, 1, 100000));
    }

    public bool IsBatchListingUnlimited
    {
        get => _isBatchListingUnlimited;
        set { if (SetProperty(ref _isBatchListingUnlimited, value)) OnPropertyChanged(nameof(IsBatchLimitEditable)); }
    }

    public bool IsBatchLimitEditable => !IsBusy && !IsBatchListingUnlimited;

    public string SubredditInput
    {
        get => _subredditInput;
        set { if (SetProperty(ref _subredditInput, value)) AddCurrentToWatchlistCommand.RaiseCanExecuteChanged(); }
    }

    public string SubredditSearchQuery
    {
        get => _subredditSearchQuery;
        set
        {
            if (SetProperty(ref _subredditSearchQuery, value))
            {
                OnPropertyChanged(nameof(IsSubredditSortEditable));
                OnPropertyChanged(nameof(IsSubredditTimeframeEnabled));
            }
        }
    }

    public RedditSort SubredditSort
    {
        get => _subredditSort;
        set { if (SetProperty(ref _subredditSort, value)) OnPropertyChanged(nameof(IsSubredditTimeframeEnabled)); }
    }

    public bool IsSubredditSortEditable =>
        !IsBusy && (!IsSubredditUnlimited || !SubredditDeepSweep || !string.IsNullOrWhiteSpace(SubredditSearchQuery));

    public bool IsSubredditTimeframeEnabled =>
        IsSubredditSortEditable && (SubredditSort == RedditSort.Top || !string.IsNullOrWhiteSpace(SubredditSearchQuery));

    public RedditTimeframe SubredditTimeframe
    {
        get => _subredditTimeframe;
        set => SetProperty(ref _subredditTimeframe, value);
    }

    public int SubredditLimit
    {
        get => _subredditLimit;
        set => SetProperty(ref _subredditLimit, Math.Clamp(value, 1, 100000));
    }

    public bool IsSubredditUnlimited
    {
        get => _isSubredditUnlimited;
        set
        {
            if (SetProperty(ref _isSubredditUnlimited, value))
            {
                OnPropertyChanged(nameof(IsSubredditLimitEditable));
                OnPropertyChanged(nameof(IsSubredditSortEditable));
                OnPropertyChanged(nameof(IsSubredditTimeframeEnabled));
            }
        }
    }

    public bool SubredditDeepSweep
    {
        get => _subredditDeepSweep;
        set
        {
            if (SetProperty(ref _subredditDeepSweep, value))
            {
                OnPropertyChanged(nameof(IsSubredditSortEditable));
                OnPropertyChanged(nameof(IsSubredditTimeframeEnabled));
            }
        }
    }

    public bool IsSubredditLimitEditable => !IsBusy && !IsSubredditUnlimited;

    public string UsernameInput
    {
        get => _usernameInput;
        set { if (SetProperty(ref _usernameInput, value)) AddCurrentToWatchlistCommand.RaiseCanExecuteChanged(); }
    }

    public RedditSort UserSort
    {
        get => _userSort;
        set { if (SetProperty(ref _userSort, value)) OnPropertyChanged(nameof(IsUserTimeframeEnabled)); }
    }

    public bool IsUserSortEditable => !IsBusy && !(IsUserUnlimited && UserDeepSweep);
    public bool IsUserTimeframeEnabled => IsUserSortEditable && UserSort == RedditSort.Top;

    public RedditTimeframe UserTimeframe
    {
        get => _userTimeframe;
        set => SetProperty(ref _userTimeframe, value);
    }

    public int UserLimit
    {
        get => _userLimit;
        set => SetProperty(ref _userLimit, Math.Clamp(value, 1, 100000));
    }

    public bool IsUserUnlimited
    {
        get => _isUserUnlimited;
        set
        {
            if (SetProperty(ref _isUserUnlimited, value))
            {
                OnPropertyChanged(nameof(IsUserLimitEditable));
                OnPropertyChanged(nameof(IsUserSortEditable));
                OnPropertyChanged(nameof(IsUserTimeframeEnabled));
            }
        }
    }

    public bool UserDeepSweep
    {
        get => _userDeepSweep;
        set
        {
            if (SetProperty(ref _userDeepSweep, value))
            {
                OnPropertyChanged(nameof(IsUserSortEditable));
                OnPropertyChanged(nameof(IsUserTimeframeEnabled));
            }
        }
    }

    public bool IsUserLimitEditable => !IsBusy && !IsUserUnlimited;

    // Personal Account Tab
    public PersonalFeedKind SelectedPersonalFeed
    {
        get => _selectedPersonalFeed;
        set
        {
            if (SetProperty(ref _selectedPersonalFeed, value))
            {
                OnPropertyChanged(nameof(IsPersonalSubredditPickerVisible));
                OnPropertyChanged(nameof(IsPersonalMultiPickerVisible));
                OnPropertyChanged(nameof(IsPersonalSortVisible));
            }
        }
    }

    public bool IsPersonalSubredditPickerVisible => SelectedPersonalFeed == PersonalFeedKind.SubscribedSubreddit;
    public bool IsPersonalMultiPickerVisible => SelectedPersonalFeed == PersonalFeedKind.Multireddit;
    public bool IsPersonalSortVisible => SelectedPersonalFeed is PersonalFeedKind.SubscribedSubreddit or PersonalFeedKind.Multireddit;

    public string? SelectedSubscribedSubreddit
    {
        get => _selectedSubscribedSubreddit;
        set => SetProperty(ref _selectedSubscribedSubreddit, value);
    }

    public RedditMultiredditInfo? SelectedMultireddit
    {
        get => _selectedMultireddit;
        set => SetProperty(ref _selectedMultireddit, value);
    }

    public RedditSort PersonalSort
    {
        get => _personalSort;
        set { if (SetProperty(ref _personalSort, value)) OnPropertyChanged(nameof(IsPersonalTimeframeEnabled)); }
    }

    public bool IsPersonalTimeframeEnabled => !IsBusy && PersonalSort == RedditSort.Top;

    public RedditTimeframe PersonalTimeframe
    {
        get => _personalTimeframe;
        set => SetProperty(ref _personalTimeframe, value);
    }

    public int PersonalLimit
    {
        get => _personalLimit;
        set => SetProperty(ref _personalLimit, Math.Clamp(value, 1, 100000));
    }

    public bool IsPersonalUnlimited
    {
        get => _isPersonalUnlimited;
        set { if (SetProperty(ref _isPersonalUnlimited, value)) OnPropertyChanged(nameof(IsPersonalLimitEditable)); }
    }

    public bool IsPersonalLimitEditable => !IsBusy && !IsPersonalUnlimited;

    // Media & Smart Filters
    public bool IncludeImages { get => _includeImages; set { if (SetProperty(ref _includeImages, value)) SaveQuickSettings(); } }
    public bool IncludeGalleries { get => _includeGalleries; set { if (SetProperty(ref _includeGalleries, value)) SaveQuickSettings(); } }
    public bool IncludeVideos { get => _includeVideos; set { if (SetProperty(ref _includeVideos, value)) SaveQuickSettings(); } }
    public NsfwFilter SelectedNsfwFilter { get => _nsfwFilter; set { if (SetProperty(ref _nsfwFilter, value)) SaveQuickSettings(); } }

    public string MinScoreText { get => _minScoreText; set { if (SetProperty(ref _minScoreText, value)) SaveQuickSettings(); } }
    public string MaxAgeDaysText { get => _maxAgeDaysText; set { if (SetProperty(ref _maxAgeDaysText, value)) SaveQuickSettings(); } }
    public string MinWidthText { get => _minWidthText; set { if (SetProperty(ref _minWidthText, value)) SaveQuickSettings(); } }
    public string MinHeightText { get => _minHeightText; set { if (SetProperty(ref _minHeightText, value)) SaveQuickSettings(); } }
    public OrientationFilter SelectedOrientation { get => _selectedOrientation; set { if (SetProperty(ref _selectedOrientation, value)) SaveQuickSettings(); } }
    public string IncludeKeywords { get => _includeKeywords; set { if (SetProperty(ref _includeKeywords, value)) SaveQuickSettings(); } }
    public string ExcludeKeywords { get => _excludeKeywords; set { if (SetProperty(ref _excludeKeywords, value)) SaveQuickSettings(); } }
    public string FlairFilter { get => _flairFilter; set { if (SetProperty(ref _flairFilter, value)) SaveQuickSettings(); } }

    // Destination & Options
    public string OutputDirectory { get => _outputDirectory; set { if (SetProperty(ref _outputDirectory, value)) SaveQuickSettings(); } }
    public FolderOrganization SelectedOrganization { get => _folderOrganization; set { if (SetProperty(ref _folderOrganization, value)) SaveQuickSettings(); } }
    public bool PutGalleriesInOwnFolder { get => _putGalleriesInOwnFolder; set { if (SetProperty(ref _putGalleriesInOwnFolder, value)) SaveQuickSettings(); } }
    public bool GroupUserDownloadsInUserFolder { get => _groupUserDownloadsInUserFolder; set { if (SetProperty(ref _groupUserDownloadsInUserFolder, value)) SaveQuickSettings(); } }
    public int MaxConcurrency { get => _maxConcurrency; set { if (SetProperty(ref _maxConcurrency, Math.Clamp(value, 1, 8))) SaveQuickSettings(); } }
    public bool SkipExisting { get => _skipExisting; set { if (SetProperty(ref _skipExisting, value)) SaveQuickSettings(); } }

    // Execution & Telemetry
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsBatchLimitEditable));
                OnPropertyChanged(nameof(IsSubredditLimitEditable));
                OnPropertyChanged(nameof(IsSubredditSortEditable));
                OnPropertyChanged(nameof(IsSubredditTimeframeEnabled));
                OnPropertyChanged(nameof(IsUserLimitEditable));
                OnPropertyChanged(nameof(IsUserSortEditable));
                OnPropertyChanged(nameof(IsUserTimeframeEnabled));
                OnPropertyChanged(nameof(IsPersonalLimitEditable));
                OnPropertyChanged(nameof(IsPersonalTimeframeEnabled));
                RaiseCommandStates();
            }
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set { if (SetProperty(ref _isPaused, value)) OnPropertyChanged(nameof(PauseResumeText)); }
    }

    public string PauseResumeText => IsPaused ? "Resume" : "Pause";

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public string TelemetryText
    {
        get => _telemetryText;
        private set { if (SetProperty(ref _telemetryText, value)) OnPropertyChanged(nameof(HasTelemetry)); }
    }

    public bool HasTelemetry => !string.IsNullOrWhiteSpace(_telemetryText);
    public double OverallProgress { get => _overallProgress; private set => SetProperty(ref _overallProgress, value); }
    public bool IsIndeterminateProgress { get => _isIndeterminateProgress; private set => SetProperty(ref _isIndeterminateProgress, value); }

    public bool IsFfmpegAvailable { get => _isFfmpegAvailable; private set => SetProperty(ref _isFfmpegAvailable, value); }
    public string FfmpegBadgeText { get => _ffmpegBadgeText; private set => SetProperty(ref _ffmpegBadgeText, value); }
    public string FfmpegTooltip { get => _ffmpegTooltip; private set => SetProperty(ref _ffmpegTooltip, value); }

    public bool IsWebUiRunning { get => _isWebUiRunning; private set => SetProperty(ref _isWebUiRunning, value); }
    public string WebUiBadgeText { get => _webUiBadgeText; private set => SetProperty(ref _webUiBadgeText, value); }
    public string WebUiTooltip { get => _webUiTooltip; private set => SetProperty(ref _webUiTooltip, value); }
    public string? WebUiPrimaryUrl { get => _webUiPrimaryUrl; private set => SetProperty(ref _webUiPrimaryUrl, value); }

    public bool IsOAuthConfigured => _settings.HasOAuthCredentials;
    public bool IsSignedInUser => _settings.IsSignedInUser;

    public string AuthBadgeText => _settings.IsSignedInUser
        ? $"u/{(string.IsNullOrWhiteSpace(_settings.OAuthUsername) ? "SignedIn" : _settings.OAuthUsername)}"
        : _settings.HasOAuthCredentials ? "Auth: OAuth2" : "Auth: Public";

    public bool IsClipboardWatcherEnabled
    {
        get => _isClipboardWatcherEnabled;
        set
        {
            if (SetProperty(ref _isClipboardWatcherEnabled, value))
            {
                OnPropertyChanged(nameof(ClipboardBadgeText));
                ClipboardWatcherToggled?.Invoke(value);
                AppendLog(value ? "Clipboard monitor enabled — copied Reddit/media links will auto-queue." : "Clipboard monitor paused.");
            }
        }
    }

    public string ClipboardBadgeText => IsClipboardWatcherEnabled ? "Clip: Watching" : "Clip: Off";

    public int WatchlistCount
    {
        get => _watchlistCount;
        private set
        {
            if (SetProperty(ref _watchlistCount, value))
            {
                OnPropertyChanged(nameof(WatchlistButtonText));
                SyncWatchlistCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string WatchlistButtonText => WatchlistCount > 0 ? $"Watchlist ({WatchlistCount})" : "Watchlist";

    // Queue Search & Filtering (debounced for instant typing with 10k+ items)
    public string QueueSearchText
    {
        get => _queueSearchText;
        set
        {
            if (SetProperty(ref _queueSearchText, value))
            {
                _queueSearchDebounce.Stop();
                _queueSearchDebounce.Start();
            }
        }
    }

    public QueueFilterMode SelectedQueueFilter
    {
        get => _selectedQueueFilter;
        set { if (SetProperty(ref _selectedQueueFilter, value)) QueueView.Refresh(); }
    }

    // Offline Library Search & Filtering (debounced for instant typing with 10k+ items)
    public string LibrarySearchText
    {
        get => _librarySearchText;
        set
        {
            if (SetProperty(ref _librarySearchText, value))
            {
                _librarySearchDebounce.Stop();
                _librarySearchDebounce.Start();
            }
        }
    }

    public string SelectedLibrarySubreddit
    {
        get => _selectedLibrarySubreddit;
        set { if (SetProperty(ref _selectedLibrarySubreddit, value)) LibraryView.Refresh(); }
    }

    public string LibrarySummaryText
    {
        get => _librarySummaryText;
        private set => SetProperty(ref _librarySummaryText, value);
    }

    public bool HasLibraryItems => LibraryItems.Count > 0;

    public bool IsLogExpanded { get => _isLogExpanded; set => SetProperty(ref _isLogExpanded, value); }

    public int TotalCount => Queue.Count;
    public int SelectedCount => _selectedCount;
    public int CompletedCount => _completedCount;
    public int SkippedCount => _skippedCount;
    public int FailedCount => _failedCount;
    public bool HasQueueItems => Queue.Count > 0;

    // Commands
    public AsyncRelayCommand ScanCommand { get; }
    public AsyncRelayCommand FetchAndDownloadCommand { get; }
    public AsyncRelayCommand DownloadSelectedCommand { get; }
    public AsyncRelayCommand RetryFailedCommand { get; }
    public AsyncRelayCommand SyncWatchlistCommand { get; }
    public RelayCommand PauseResumeCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand PasteClipboardCommand { get; }
    public RelayCommand ClearUrlsCommand { get; }
    public RelayCommand AddCurrentToWatchlistCommand { get; }
    public RelayCommand ToggleClipboardWatcherCommand { get; }
    public AsyncRelayCommand RefreshPersonalListsCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }
    public RelayCommand ClearCompletedCommand { get; }
    public RelayCommand ClearFailedCommand { get; }
    public RelayCommand ClearQueueCommand { get; }
    public AsyncRelayCommand RefreshLibraryCommand { get; }
    public AsyncRelayCommand PruneLibraryCommand { get; }
    public RelayCommand BrowseOutputFolderCommand { get; }
    public RelayCommand OpenOutputFolderCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public RelayCommand SetLimitPresetCommand { get; }
    public RelayCommand ApplyWallpaperPresetCommand { get; }
    public RelayCommand ClearSmartFiltersCommand { get; }

    public IReadOnlyList<MediaItemViewModel> GetFilteredQueueSnapshot() =>
        QueueView.Cast<MediaItemViewModel>().ToList();

    public IReadOnlyList<MediaItemViewModel> GetFilteredLibrarySnapshot() =>
        LibraryView.Cast<MediaItemViewModel>().ToList();

    public void RequestRowThumbnail(MediaItemViewModel vm) =>
        _ = vm.EnsureThumbnailLoadedAsync(_thumbnailLoader, _settings.UserAgent, TrackHydratedThumbnail);

    private void TrackHydratedThumbnail(MediaItemViewModel vm)
    {
        _hydratedThumbRing.Enqueue(vm);
        while (_hydratedThumbRing.Count > MaxHydratedThumbnails)
        {
            var oldest = _hydratedThumbRing.Dequeue();
            if (!ReferenceEquals(oldest, vm))
                oldest.ReleaseThumbnail();
        }
    }

    public void SaveWindowGeometry(double width, double height, double left, double top, bool maximized)
    {
        _settings.SavedWindowWidth = width;
        _settings.SavedWindowHeight = height;
        _settings.SavedWindowLeft = left;
        _settings.SavedWindowTop = top;
        _settings.SavedWindowMaximized = maximized;
        SaveQuickSettings();
    }

    public void SaveViewerGeometry(double width, double height, double left, double top, bool maximized)
    {
        _settings.ViewerWindowWidth = width;
        _settings.ViewerWindowHeight = height;
        _settings.ViewerWindowLeft = left;
        _settings.ViewerWindowTop = top;
        _settings.ViewerWindowMaximized = maximized;
        SaveQuickSettings();
    }

    public void SaveViewerPreferences(double volume, bool muted, int slideshowSeconds, bool showFilmstripForAll)
    {
        _settings.ViewerVolume = Math.Clamp(volume, 0.0, 1.0);
        _settings.ViewerMuted = muted;
        _settings.ViewerSlideshowSeconds = Math.Clamp(slideshowSeconds, 2, 60);
        _settings.ViewerShowFilmstripForAll = showFilmstripForAll;
        SaveQuickSettings();
    }

    public void SavePendingQueueSnapshot(bool synchronous = false)
    {
        if (!_settings.PersistPendingQueue)
        {
            if (synchronous)
                _queueStore.Clear();
            else
                _ = Task.Run(() => _queueStore.Clear());
            return;
        }

        // Only persist genuinely unfinished items (Queued / Cancelled) — never persist Failed items across restarts!
        var pending = Queue
            .Where(vm => vm.Status is DownloadStatus.Queued or DownloadStatus.Cancelled)
            .Select(vm => vm.Item)
            .ToList();

        if (synchronous)
        {
            try { _queueStore.SavePending(pending); } catch { }
        }
        else
        {
            // Persist multi-MB pending_queue.json off the UI thread so Clear Done / Stop never stutters!
            _ = Task.Run(() =>
            {
                try { _queueStore.SavePending(pending); } catch { }
            });
        }
    }

    public void EmitWebEvent(string type, object? payload = null)
    {
        try { WebEventEmitted?.Invoke(new WebBridgeEvent(type, payload)); } catch { }
    }

    public async Task SyncWebServerStateAsync()
    {
        if (!_settings.WebUiEnabled)
        {
            if (_webHost is not null)
            {
                await _webHost.DisposeAsync();
                _webHost = null;
                _webBridge?.Dispose();
                _webBridge = null;
                AppendLog("Built-in Web UI stopped.");
            }
            IsWebUiRunning = false;
            WebUiBadgeText = "Web: Off";
            WebUiPrimaryUrl = null;
            WebUiTooltip = "Built-in Web UI is off — click to configure in Settings.";
            return;
        }

        // Restart if not running or bind/port changed
        if (_webHost is { IsRunning: true } &&
            string.Equals(_webHost.BindAddress, _settings.WebUiBindAddress, StringComparison.OrdinalIgnoreCase) &&
            _webHost.ActualPort == _settings.WebUiPort)
        {
            return;
        }

        try
        {
            if (_webHost is not null)
            {
                await _webHost.DisposeAsync();
                _webHost = null;
                _webBridge?.Dispose();
                _webBridge = null;
            }

            _webBridge = new DesktopWebBridge(this);
            _webHost = new WebUiHost(_webBridge);
            await _webHost.StartAsync(_settings.WebUiBindAddress, _settings.WebUiPort, quietLogging: true);

            var endpoints = _webHost.GetAccessibleEndpoints();
            var localUrl = endpoints.FirstOrDefault(e => e.Kind == NetworkEndpointKind.Loopback)?.Url
                ?? endpoints.FirstOrDefault()?.Url
                ?? $"http://localhost:{_webHost.ActualPort}";
            IsWebUiRunning = true;
            WebUiBadgeText = $"Web: :{_webHost.ActualPort}";
            WebUiPrimaryUrl = localUrl;
            WebUiTooltip = "Built-in Web UI running (click to open):\n" +
                string.Join("\n", endpoints.Select(e => $"• {e.Url}  [{e.ProviderLabel}: {e.InterfaceName}]"));
            AppendLog($"Built-in Web UI listening ({_settings.WebUiBindAddress}): " +
                string.Join(" , ", endpoints.Select(e => $"{e.Url} ({e.ProviderLabel})")));
        }
        catch (Exception ex)
        {
            IsWebUiRunning = false;
            WebUiBadgeText = "Web: Error";
            WebUiPrimaryUrl = null;
            WebUiTooltip = $"Could not start Web UI: {ex.Message}";
            AppendLog($"Built-in Web UI failed to start: {ex.Message}");
        }
    }

    public void OpenWebUiInBrowser()
    {
        if (string.IsNullOrWhiteSpace(WebUiPrimaryUrl))
            return;
        try { Process.Start(new ProcessStartInfo(WebUiPrimaryUrl) { UseShellExecute = true }); } catch { }
    }

    public WebActionResult WebSubmitUrls(string urlsText, int limit, bool unlimited, bool downloadImmediately)
    {
        if (IsBusy) return new WebActionResult(false, "Another download or scan operation is already running.");
        if (string.IsNullOrWhiteSpace(urlsText)) return new WebActionResult(false, "Please enter at least one URL.");
        ActiveSourceMode = SourceMode.PastedUrls;
        UrlsText = urlsText;
        BatchListingLimit = Math.Clamp(limit, 1, 100000);
        IsBatchListingUnlimited = unlimited;
        _ = RunWorkflowAsync(downloadAfterScan: downloadImmediately);
        return new WebActionResult(true, downloadImmediately ? "Started URL fetch & download." : "Started URL scan.");
    }

    public WebActionResult WebSubmitSubreddit(
        string subreddit, string? searchQuery, RedditSort sort, RedditTimeframe timeframe,
        int limit, bool unlimited, bool deepSweep, bool downloadImmediately)
    {
        if (IsBusy) return new WebActionResult(false, "Another download or scan operation is already running.");
        if (string.IsNullOrWhiteSpace(subreddit)) return new WebActionResult(false, "Please enter a subreddit name.");
        ActiveSourceMode = SourceMode.Subreddit;
        SubredditInput = subreddit;
        SubredditSearchQuery = searchQuery ?? string.Empty;
        SubredditSort = sort;
        SubredditTimeframe = timeframe;
        SubredditLimit = Math.Clamp(limit, 1, 100000);
        IsSubredditUnlimited = unlimited;
        SubredditDeepSweep = deepSweep;
        _ = RunWorkflowAsync(downloadAfterScan: downloadImmediately);
        return new WebActionResult(true, $"Started {(downloadImmediately ? "download" : "scan")} for {subreddit}.");
    }

    public WebActionResult WebSubmitUser(
        string username, RedditSort sort, RedditTimeframe timeframe,
        int limit, bool unlimited, bool deepSweep, bool downloadImmediately)
    {
        if (IsBusy) return new WebActionResult(false, "Another download or scan operation is already running.");
        if (string.IsNullOrWhiteSpace(username)) return new WebActionResult(false, "Please enter a username.");
        ActiveSourceMode = SourceMode.User;
        UsernameInput = username;
        UserSort = sort;
        UserTimeframe = timeframe;
        UserLimit = Math.Clamp(limit, 1, 100000);
        IsUserUnlimited = unlimited;
        UserDeepSweep = deepSweep;
        _ = RunWorkflowAsync(downloadAfterScan: downloadImmediately);
        return new WebActionResult(true, $"Started {(downloadImmediately ? "download" : "scan")} for {username}.");
    }

    public WebActionResult WebStartDownloadSelected()
    {
        if (IsBusy) return new WebActionResult(false, "Another operation is already running.");
        if (SelectedCount == 0) return new WebActionResult(false, "No selected items in queue.");
        _ = DownloadSelectedAsync();
        return new WebActionResult(true, $"Downloading {SelectedCount} selected item(s).");
    }

    public WebActionResult WebRetryFailed()
    {
        if (IsBusy) return new WebActionResult(false, "Another operation is already running.");
        if (FailedCount == 0) return new WebActionResult(false, "No failed items to retry.");
        _ = RetryFailedAsync();
        return new WebActionResult(true, "Retrying failed item(s).");
    }

    public WebActionResult WebSyncWatchlist(string? singleEntryId)
    {
        if (IsBusy) return new WebActionResult(false, "Another operation is already running.");
        _ = SyncWatchlistAsync(isScheduled: false, singleEntryId: singleEntryId);
        return new WebActionResult(true, "Watchlist sync started.");
    }

    public WebActionResult WebDeleteLibraryItem(string uniqueKey)
    {
        var rec = _historyStore.TryGetRecordByKey(uniqueKey);
        if (rec is null || string.IsNullOrWhiteSpace(rec.LocalPath))
            return new WebActionResult(false, "Item not found in library.");

        var libMatch = LibraryItems.FirstOrDefault(x =>
            string.Equals(x.UniqueKey, uniqueKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.LocalFilePath, rec.LocalPath, StringComparison.OrdinalIgnoreCase));

        if (libMatch is not null)
        {
            DeleteMediaFile(libMatch);
            return new WebActionResult(true, $"Deleted {Path.GetFileName(rec.LocalPath)}.");
        }

        var path = rec.LocalPath;
        _ = Task.Run(() =>
        {
            if (RecycleBinHelper.DeleteFile(path, allowRecycleBin: true, out _))
            {
                _historyStore.RemoveRecordByPath(path);
                _loadedLibraryVersion = _historyStore.Version;
                EmitWebEvent("library");
                EmitWebEvent("status");
            }
        });
        return new WebActionResult(true, $"Deleted {Path.GetFileName(path)}.");
    }

    public void RefreshWatchlistCount()
    {
        WatchlistCount = _watchlistStore.Load().Count(e => e.Enabled);
        EmitWebEvent("watchlist");
        EmitWebEvent("status");
    }

    public async Task RefreshOfflineLibraryAsync(bool force = false)
    {
        var currentVersion = _historyStore.Version;
        if (!force && _loadedLibraryVersion == currentVersion && LibraryItems.Count > 0)
            return;

        _libraryLoadCts?.Cancel();
        _libraryLoadCts?.Dispose();
        _libraryLoadCts = new CancellationTokenSource();
        var ct = _libraryLoadCts.Token;

        _isLibraryLoading = true;
        PruneLibraryCommand.RaiseCanExecuteChanged();
        if (LibraryItems.Count == 0)
            LibrarySummaryText = "Loading downloaded library...";

        try
        {
            var preferPhotos = new Func<bool>(() => _settings.OpenImagesAndGifsInWindowsPhotos);

            // Build all ViewModels & subreddit index off the UI thread with ZERO synchronous SMB File.Exists calls!
            var result = await Task.Run(() =>
            {
                var records = _historyStore.GetLibraryRecords();
                var vms = new List<MediaItemViewModel>(records.Count);
                var subSet = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                long totalBytes = 0;

                foreach (var rec in records)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(rec.LocalPath))
                        continue;

                    var ext = Path.GetExtension(rec.LocalPath);
                    var sub = string.IsNullOrWhiteSpace(rec.Subreddit) ? "saved" : rec.Subreddit;
                    subSet.Add(sub);
                    if (rec.FileSize > 0) totalBytes += rec.FileSize;

                    var item = new MediaItem
                    {
                        UniqueKey = rec.UniqueKey,
                        PostId = rec.UniqueKey,
                        Subreddit = sub,
                        Author = string.IsNullOrWhiteSpace(rec.Author) ? "unknown" : rec.Author,
                        PostTitle = string.IsNullOrWhiteSpace(rec.PostTitle) ? Path.GetFileNameWithoutExtension(rec.LocalPath) : rec.PostTitle,
                        PostPermalink = rec.PostPermalink,
                        CreatedUtc = rec.DownloadedUtc,
                        Kind = rec.Kind,
                        MediaUrl = rec.LocalPath,
                        Width = rec.Width > 0 ? rec.Width : null,
                        Height = rec.Height > 0 ? rec.Height : null,
                        FileExtension = string.IsNullOrWhiteSpace(ext) ? ".jpg" : ext,
                        SuggestedFileName = Path.GetFileName(rec.LocalPath)
                    };

                    var vm = new MediaItemViewModel(item, preferPhotos)
                    {
                        LocalFilePath = rec.LocalPath,
                        Status = DownloadStatus.Completed,
                        StatusText = rec.FileSize > 0 ? FileNameHelper.FormatBytes(rec.FileSize) : "Saved",
                        ProgressPercent = 100
                    };

                    vms.Add(vm);
                }

                var subList = new List<string>(subSet.Count + 1) { "All Subreddits" };
                foreach (var s in subSet) subList.Add($"r/{s}");

                return (Vms: vms, Subreddits: subList, TotalBytes: totalBytes, Version: _historyStore.Version, HashCount: _historyStore.PerceptualHashCount);
            }, ct);

            if (ct.IsCancellationRequested)
                return;

            _loadedLibraryVersion = result.Version;
            _libraryTotalBytes = result.TotalBytes;

            var prevSub = SelectedLibrarySubreddit;
            LibrarySubreddits.ReplaceAll(result.Subreddits);
            _selectedLibrarySubreddit = result.Subreddits.Contains(prevSub) ? prevSub : "All Subreddits";
            OnPropertyChanged(nameof(SelectedLibrarySubreddit));

            // Single atomic Reset instead of N individual CollectionChanged notifications!
            LibraryItems.ReplaceAll(result.Vms);
            UpdateLibrarySummary(result.HashCount);
            OnPropertyChanged(nameof(HasLibraryItems));
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer refresh
        }
        finally
        {
            _isLibraryLoading = false;
            PruneLibraryCommand.RaiseCanExecuteChanged();
        }
    }

    private void UpdateLibrarySummary(int? perceptualHashCount = null)
    {
        var hashes = perceptualHashCount ?? _historyStore.PerceptualHashCount;
        LibrarySummaryText = $"{LibraryItems.Count:N0} files in library  •  {FileNameHelper.FormatBytes(_libraryTotalBytes)}  •  {hashes:N0} visual hashes";
    }

    public async Task PruneOfflineLibraryAsync()
    {
        _isLibraryLoading = true;
        PruneLibraryCommand.RaiseCanExecuteChanged();
        LibrarySummaryText = "Checking library files on disk / NAS...";
        try
        {
            var removed = await Task.Run(() => _historyStore.PruneMissingFiles());
            await RefreshOfflineLibraryAsync(force: true);
            StatusMessage = $"Library pruned — removed {removed:N0} missing file reference(s).";
            AppendLog(StatusMessage);
        }
        finally
        {
            _isLibraryLoading = false;
            PruneLibraryCommand.RaiseCanExecuteChanged();
        }
    }

    public void DeleteLibraryFile(MediaItemViewModel vm) => DeleteMediaFile(vm);

    public void DeleteMediaFile(MediaItemViewModel vm)
    {
        if (string.IsNullOrWhiteSpace(vm.LocalFilePath))
            return;

        var path = vm.LocalFilePath;
        var fileName = Path.GetFileName(path);

        // Remove from Library if present (match by reference or same local path)
        if (!LibraryItems.Remove(vm))
        {
            var libMatch = LibraryItems.FirstOrDefault(x =>
                string.Equals(x.LocalFilePath, path, StringComparison.OrdinalIgnoreCase));
            if (libMatch is not null)
                LibraryItems.Remove(libMatch);
        }

        // Remove from Queue if present (when not busy) or clear local path state if busy
        var queueMatch = Queue.Contains(vm)
            ? vm
            : Queue.FirstOrDefault(x => string.Equals(x.LocalFilePath, path, StringComparison.OrdinalIgnoreCase));
        if (queueMatch is not null)
        {
            if (!IsBusy)
            {
                Queue.Remove(queueMatch);
                _itemLookup.Remove(queueMatch.UniqueKey);
                RefreshStats();
                SavePendingQueueSnapshot();
            }
            else
            {
                queueMatch.LocalFilePath = null;
                queueMatch.Status = DownloadStatus.Cancelled;
                queueMatch.StatusText = "Deleted";
            }
        }

        OnPropertyChanged(nameof(HasLibraryItems));
        UpdateLibrarySummary();
        StatusMessage = RecycleBinHelper.SupportsRecycleBin(path)
            ? $"Moved {fileName} to Recycle Bin."
            : $"Deleted {fileName} from disk.";

        _ = Task.Run(() =>
        {
            if (!RecycleBinHelper.DeleteFile(path, allowRecycleBin: true, out var error))
            {
                Application.Current?.Dispatcher.InvokeAsync(() =>
                    StatusMessage = $"Could not delete file: {error}");
                return;
            }

            _historyStore.RemoveRecordByPath(path);
            _loadedLibraryVersion = _historyStore.Version;
            EmitWebEvent("library");
            EmitWebEvent("queue");
            EmitWebEvent("status");
        });
    }

    public async Task RefreshFfmpegStatusAsync()
    {
        var status = await FfmpegMuxer.CheckAvailabilityAsync(_settings.FfmpegPath);
        IsFfmpegAvailable = status.IsAvailable;
        FfmpegBadgeText = status.IsAvailable ? "FFmpeg: Ready" : "FFmpeg: Missing";
        FfmpegTooltip = status.IsAvailable
            ? $"{status.VersionText}\n{status.ResolvedPath}"
            : status.VersionText;

        AppendLog(status.IsAvailable
            ? $"FFmpeg detected: {status.ResolvedPath}"
            : "FFmpeg not found — videos with separate audio tracks will download as video-only until FFmpeg is configured.");
    }

    public async Task RefreshPersonalListsAsync()
    {
        if (!IsSignedInUser)
            return;

        try
        {
            var subs = await _redditClient.FetchSubscribedSubredditsAsync(_settings, AppendLog);
            var multis = await _redditClient.FetchMultiredditsAsync(_settings, AppendLog);

            SubscribedSubreddits.Clear();
            foreach (var s in subs) SubscribedSubreddits.Add(s);
            if (SelectedSubscribedSubreddit is null && SubscribedSubreddits.Count > 0)
                SelectedSubscribedSubreddit = SubscribedSubreddits[0];

            Multireddits.Clear();
            foreach (var m in multis) Multireddits.Add(m);
            if (SelectedMultireddit is null && Multireddits.Count > 0)
                SelectedMultireddit = Multireddits[0];

            AppendLog($"Loaded {subs.Count} subscribed subreddits and {multis.Count} multireddits.");
        }
        catch (Exception ex)
        {
            AppendLog($"Personal feeds refresh error: {ex.Message}");
        }
    }

    public void ApplyUpdatedSettings(AppSettings updated)
    {
        _settings = updated;
        _settingsStore.Save(_settings);
        _throttler.SetLimitKBps(_settings.MaxBandwidthKBps);

        OutputDirectory = _settings.OutputDirectory;
        SelectedOrganization = _settings.FolderOrganization;
        PutGalleriesInOwnFolder = _settings.PutGalleriesInOwnFolder;
        GroupUserDownloadsInUserFolder = _settings.GroupUserDownloadsInUserFolder;
        MaxConcurrency = _settings.MaxConcurrency;
        SkipExisting = _settings.SkipExisting;
        OnPropertyChanged(nameof(IsOAuthConfigured));
        OnPropertyChanged(nameof(IsSignedInUser));
        OnPropertyChanged(nameof(AuthBadgeText));
        RefreshPersonalListsCommand.RaiseCanExecuteChanged();
        ConfigureAutoSyncTimer();

        _ = RefreshFfmpegStatusAsync();
        if (IsSignedInUser)
            _ = RefreshPersonalListsAsync();
        _ = SyncWebServerStateAsync();

        AppendLog("Settings saved.");
        EmitWebEvent("settings");
        EmitWebEvent("status");
    }

    public void AddDroppedText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        ActiveSourceMode = SourceMode.PastedUrls;
        UrlsText = string.IsNullOrWhiteSpace(UrlsText)
            ? text.Trim()
            : $"{UrlsText.TrimEnd()}{Environment.NewLine}{text.Trim()}";
    }

    public void HandleClipboardUrls(IReadOnlyList<string> urls)
    {
        if (urls.Count == 0)
            return;

        var existing = new HashSet<string>(RedditUrlParser.SplitBatchInput(UrlsText), StringComparer.OrdinalIgnoreCase);
        var fresh = urls.Where(u => existing.Add(u)).ToList();
        if (fresh.Count == 0)
            return;

        var joined = string.Join(Environment.NewLine, fresh);
        UrlsText = string.IsNullOrWhiteSpace(UrlsText)
            ? joined
            : $"{UrlsText.TrimEnd()}{Environment.NewLine}{joined}";

        StatusMessage = $"Clipboard captured {fresh.Count} Reddit/media URL(s) into Pasted URLs.";
        AppendLog(StatusMessage);
    }

    public async Task SyncWatchlistAsync(bool isScheduled = false, string? singleEntryId = null)
    {
        var entries = _watchlistStore.Load();
        var enabled = !string.IsNullOrWhiteSpace(singleEntryId)
            ? entries.Where(e => string.Equals(e.Id, singleEntryId, StringComparison.OrdinalIgnoreCase)).ToList()
            : entries.Where(e => e.Enabled).ToList();
        if (enabled.Count == 0)
        {
            if (!isScheduled) StatusMessage = "No enabled Watchlist items to sync.";
            return;
        }

        var beforeCompleted = CompletedCount;
        var filter = BuildFilter();
        StartNewRunTokens(out var ct, out var pauseToken);

        IsBusy = true;
        IsIndeterminateProgress = true;
        OverallProgress = 0;
        TelemetryText = string.Empty;

        try
        {
            SyncSettingsFromQuickControls();
            var outDir = _settings.OutputDirectory;
            await Task.Run(() => Directory.CreateDirectory(outDir), ct);

            var channel = Channel.CreateUnbounded<MediaItem>();
            var totalQueued = 0;
            var finished = 0;
            var scanningDone = false;

            var dlProgress = CreateDownloadProgressHandler(
                () => totalQueued, () => finished, () => finished++, () => scanningDone);
            var telemetryProgress = CreateTelemetryHandler();

            var dlTask = _downloader.DownloadStreamAsync(
                channel.Reader, _settings, dlProgress, AppendLog, ct, pauseToken,
                _throttler, telemetryProgress, () => Volatile.Read(ref totalQueued));

            try
            {
                for (var i = 0; i < enabled.Count; i++)
                {
                    await pauseToken.WaitWhilePausedAsync(ct);
                    var entry = enabled[i];
                    var scanProgress = new Progress<ScanProgress>(p =>
                        StatusMessage = $"[Watchlist {i + 1}/{enabled.Count}] {p.Message}");

                    Action<IReadOnlyList<MediaItem>> onBatch = batch =>
                    {
                        var runnable = DispatchAddItemsToQueueAndCollectRunnable(batch);
                        foreach (var item in runnable)
                        {
                            Interlocked.Increment(ref totalQueued);
                            channel.Writer.TryWrite(item);
                        }
                    };

                    IReadOnlyList<MediaItem> found = entry.SourceMode == SourceMode.User
                        ? await _redditClient.FetchUserPostsAsync(
                            entry.Target, entry.Sort, entry.Timeframe, entry.IsUnlimited ? null : entry.Limit,
                            filter, _settings, scanProgress, AppendLog, ct, entry.DeepSweep, onBatch, pauseToken)
                        : await _redditClient.FetchSubredditAsync(
                            entry.Target, entry.Sort, entry.Timeframe, entry.IsUnlimited ? null : entry.Limit,
                            filter, _settings, scanProgress, AppendLog, ct, entry.DeepSweep, onBatch, pauseToken);

                    entry.LastSyncedUtc = DateTimeOffset.UtcNow;
                    entry.LastMediaFound = found.Count;
                    _watchlistStore.Save(entries);
                }
            }
            finally
            {
                scanningDone = true;
                channel.Writer.TryComplete();
            }

            if (totalQueued > 0)
            {
                IsIndeterminateProgress = false;
                OverallProgress = Math.Min(100, finished * 100.0 / totalQueued);
            }

            await dlTask;
            OverallProgress = 100;
            var newlySaved = CompletedCount - beforeCompleted;
            StatusMessage = $"Watchlist sync complete — {newlySaved:N0} new saved ({SkippedCount:N0} skipped, {FailedCount:N0} failed).";
            AppendLog(StatusMessage);

            if (!isScheduled || newlySaved > 0)
                MaybeNotifyCompletion("Watchlist Sync Complete", StatusMessage);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"Watchlist sync cancelled — {CompletedCount:N0} downloaded.";
            AppendLog(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Watchlist sync error: {ex.Message}";
            AppendLog(StatusMessage);
        }
        finally
        {
            FinishRunTokens();
            SavePendingQueueSnapshot();
            if (ActiveWorkspaceTab == WorkspaceTab.Library) _ = RefreshOfflineLibraryAsync(force: false);
        }
    }

    private void ConfigureAutoSyncTimer()
    {
        _autoSyncTimer.Stop();
        if (_settings.AutoSyncWatchlistIntervalHours > 0)
        {
            _autoSyncTimer.Interval = TimeSpan.FromHours(Math.Clamp(_settings.AutoSyncWatchlistIntervalHours, 1, 168));
            _autoSyncTimer.Start();
            AppendLog($"Scheduled Watchlist auto-sync enabled (every {_settings.AutoSyncWatchlistIntervalHours}h).");
        }
    }

    private void AutoSyncTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsBusy && WatchlistCount > 0)
        {
            AppendLog("Starting scheduled Watchlist auto-sync...");
            _ = SyncWatchlistAsync(isScheduled: true);
        }
    }

    private void RestorePendingQueueIfEnabled()
    {
        if (!_settings.PersistPendingQueue)
            return;

        var pending = _queueStore.LoadPending();
        if (pending.Count == 0)
            return;

        AddItemsToQueueInternal(pending);
        StatusMessage = $"Restored {pending.Count:N0} unfinished item(s) from your previous session — click Download Selected to resume.";
        AppendLog(StatusMessage);
    }

    private async Task ScanOnlyAsync() => await RunWorkflowAsync(downloadAfterScan: false);
    private async Task FetchAndDownloadAsync() => await RunWorkflowAsync(downloadAfterScan: true);

    private async Task RunWorkflowAsync(bool downloadAfterScan)
    {
        var filter = BuildFilter();
        if (!filter.IncludeImages && !filter.IncludeGalleries && !filter.IncludeVideos)
        {
            StatusMessage = "Enable at least one media type filter (Images, Galleries, or Videos).";
            return;
        }

        ActiveWorkspaceTab = WorkspaceTab.Queue;
        StartNewRunTokens(out var ct, out var pauseToken);

        IsBusy = true;
        IsIndeterminateProgress = true;
        OverallProgress = 0;
        TelemetryText = string.Empty;

        try
        {
            if (!downloadAfterScan)
            {
                var discovered = await FetchFromActiveSourceAsync(
                    filter,
                    onBatchFound: DispatchAddItemsToQueue,
                    pauseToken,
                    ct);

                StatusMessage = discovered.Count == 0
                    ? "Scan complete — no downloadable media found for the current filters."
                    : $"Scan complete — {discovered.Count:N0} media item(s) ready in queue.";
                AppendLog(StatusMessage);
                return;
            }

            SyncSettingsFromQuickControls();
            var outDir = _settings.OutputDirectory;
            await Task.Run(() => Directory.CreateDirectory(outDir), ct);

            var channel = Channel.CreateUnbounded<MediaItem>();
            var totalQueuedForRun = 0;
            var finishedInRun = 0;
            var scanningDone = false;

            var dlProgress = CreateDownloadProgressHandler(
                () => totalQueuedForRun, () => finishedInRun, () => finishedInRun++, () => scanningDone);
            var telemetryProgress = CreateTelemetryHandler();

            var downloadTask = _downloader.DownloadStreamAsync(
                channel.Reader, _settings, dlProgress, AppendLog, ct, pauseToken,
                _throttler, telemetryProgress, () => Volatile.Read(ref totalQueuedForRun));

            IReadOnlyList<MediaItem> discoveredAll = [];
            try
            {
                discoveredAll = await FetchFromActiveSourceAsync(
                    filter,
                    onBatchFound: batch =>
                    {
                        var runnableItems = DispatchAddItemsToQueueAndCollectRunnable(batch);
                        foreach (var item in runnableItems)
                        {
                            Interlocked.Increment(ref totalQueuedForRun);
                            channel.Writer.TryWrite(item);
                        }
                    },
                    pauseToken,
                    ct);
            }
            finally
            {
                scanningDone = true;
                channel.Writer.TryComplete();
            }

            if (totalQueuedForRun > 0)
            {
                IsIndeterminateProgress = false;
                OverallProgress = Math.Min(100, finishedInRun * 100.0 / totalQueuedForRun);
            }

            await downloadTask;

            if (discoveredAll.Count == 0 && totalQueuedForRun == 0)
            {
                StatusMessage = "Scan complete — no downloadable media found for the current filters.";
            }
            else
            {
                OverallProgress = 100;
                StatusMessage = $"Finished — {CompletedCount:N0} downloaded, {SkippedCount:N0} skipped, {FailedCount:N0} failed.";
                MaybeNotifyCompletion("Downloads Finished", StatusMessage);
            }

            AppendLog(StatusMessage);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"Cancelled — {CompletedCount:N0} downloaded, {TotalCount:N0} in queue.";
            AppendLog("Operation cancelled by user.");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
            AppendLog($"Scan error: {ex.Message}");
        }
        finally
        {
            FinishRunTokens();
            SavePendingQueueSnapshot();
        }
    }

    private async Task<IReadOnlyList<MediaItem>> FetchFromActiveSourceAsync(
        MediaFilterOptions filter,
        Action<IReadOnlyList<MediaItem>> onBatchFound,
        PauseToken pauseToken,
        CancellationToken ct)
    {
        var progress = new Progress<ScanProgress>(p =>
        {
            StatusMessage = p.Message;
            if (p.TargetTotal > 1)
            {
                IsIndeterminateProgress = false;
                OverallProgress = p.TargetIndex * 100.0 / p.TargetTotal;
            }
        });

        Action<string> log = AppendLog;

        return ActiveSourceMode switch
        {
            SourceMode.PastedUrls => await FetchPastedUrlsAsync(filter, progress, log, onBatchFound, pauseToken, ct),
            SourceMode.Subreddit => await _redditClient.FetchSubredditAsync(
                SubredditInput, SubredditSort, SubredditTimeframe,
                IsSubredditUnlimited ? null : SubredditLimit,
                filter, _settings, progress, log, ct,
                deepSweepAllSorts: IsSubredditUnlimited && SubredditDeepSweep,
                onBatchFound: onBatchFound, pauseToken: pauseToken,
                searchQuery: SubredditSearchQuery),
            SourceMode.User => await _redditClient.FetchUserPostsAsync(
                UsernameInput, UserSort, UserTimeframe,
                IsUserUnlimited ? null : UserLimit,
                filter, _settings, progress, log, ct,
                deepSweepAllSorts: IsUserUnlimited && UserDeepSweep,
                onBatchFound: onBatchFound, pauseToken: pauseToken),
            SourceMode.Personal => await _redditClient.FetchPersonalFeedAsync(
                SelectedPersonalFeed,
                SelectedPersonalFeed == PersonalFeedKind.Multireddit
                    ? SelectedMultireddit?.Path
                    : SelectedSubscribedSubreddit,
                PersonalSort, PersonalTimeframe,
                IsPersonalUnlimited ? null : PersonalLimit,
                filter, _settings, progress, log, ct,
                deepSweepAllSorts: IsPersonalUnlimited && SelectedPersonalFeed == PersonalFeedKind.SubscribedSubreddit,
                onBatchFound: onBatchFound, pauseToken: pauseToken),
            _ => []
        };
    }

    private async Task<IReadOnlyList<MediaItem>> FetchPastedUrlsAsync(
        MediaFilterOptions filter,
        IProgress<ScanProgress> progress,
        Action<string> log,
        Action<IReadOnlyList<MediaItem>> onBatchFound,
        PauseToken pauseToken,
        CancellationToken ct)
    {
        var inputs = RedditUrlParser.SplitBatchInput(UrlsText);
        if (inputs.Count == 0)
            throw new InvalidOperationException("Paste at least one Reddit, Imgur, RedGifs, Streamable, Giphy, or direct media URL.");

        log($"Parsing {inputs.Count} pasted input(s)...");
        return await _redditClient.FetchFromUrlsAsync(
            inputs,
            IsBatchListingUnlimited ? null : BatchListingLimit,
            filter, _settings, progress, log, ct,
            deepSweepAllSorts: IsBatchListingUnlimited,
            onBatchFound: onBatchFound, pauseToken: pauseToken);
    }

    private async Task DownloadSelectedAsync()
    {
        var targets = Queue
            .Where(vm => vm.IsSelected && vm.Status is DownloadStatus.Queued or DownloadStatus.Failed or DownloadStatus.Cancelled)
            .ToList();

        if (targets.Count == 0)
        {
            StatusMessage = "No queued or failed selected items to download.";
            return;
        }

        StartNewRunTokens(out var ct, out var pauseToken);
        IsBusy = true;
        try
        {
            await ExecuteDownloadsAsync(targets, pauseToken, ct);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Download cancelled.";
            AppendLog("Download cancelled by user.");
        }
        finally
        {
            FinishRunTokens();
            SavePendingQueueSnapshot();
        }
    }

    private async Task RetryFailedAsync()
    {
        // Restore any auto-removed failed items back into the queue so they can be retried cleanly
        if (_archivedFailedItems.Count > 0)
        {
            foreach (var archived in _archivedFailedItems)
            {
                if (!_itemLookup.ContainsKey(archived.UniqueKey))
                {
                    _itemLookup[archived.UniqueKey] = archived;
                    Queue.Add(archived);
                }
            }
            _archivedFailedItems.Clear();
        }

        var failed = Queue.Where(vm => vm.Status == DownloadStatus.Failed).ToList();
        if (failed.Count == 0)
            return;

        foreach (var vm in failed)
            vm.ResetForRetry();

        RefreshStats();
        StartNewRunTokens(out var ct, out var pauseToken);

        IsBusy = true;
        try
        {
            await ExecuteDownloadsAsync(failed, pauseToken, ct);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Retry cancelled.";
        }
        finally
        {
            FinishRunTokens();
            SavePendingQueueSnapshot();
        }
    }

    private async Task ExecuteDownloadsAsync(List<MediaItemViewModel> targets, PauseToken pauseToken, CancellationToken ct)
    {
        if (targets.Count == 0)
            return;

        SyncSettingsFromQuickControls();
        var outDir = _settings.OutputDirectory;
        await Task.Run(() => Directory.CreateDirectory(outDir), ct);

        IsIndeterminateProgress = false;
        OverallProgress = 0;
        TelemetryText = string.Empty;
        var finished = 0;
        var total = targets.Count;

        StatusMessage = $"Downloading {total:N0} media item(s) ({_settings.MaxConcurrency} concurrent)...";
        AppendLog($"Starting download of {total:N0} item(s) to '{_settings.OutputDirectory}'...");

        var progress = CreateDownloadProgressHandler(() => total, () => finished, () => finished++, () => true);
        var telemetryProgress = CreateTelemetryHandler();

        var mediaItems = targets.Select(t => t.Item).ToList();
        await _downloader.DownloadBatchAsync(mediaItems, _settings, progress, AppendLog, ct, pauseToken, _throttler, telemetryProgress);

        OverallProgress = 100;
        RefreshStats();
        StatusMessage = $"Finished — {CompletedCount:N0} downloaded, {SkippedCount:N0} skipped, {FailedCount:N0} failed.";
        AppendLog(StatusMessage);
        MaybeNotifyCompletion("Downloads Finished", StatusMessage);
    }

    private IProgress<DownloadItemProgress> CreateDownloadProgressHandler(
        Func<int> totalProvider,
        Func<int> finishedProvider,
        Action incrementFinished,
        Func<bool> scanningDoneProvider)
    {
        return new Progress<DownloadItemProgress>(p =>
        {
            if (!_itemLookup.TryGetValue(p.UniqueKey, out var vm))
                return;

            var wasTerminal = vm.Status is DownloadStatus.Completed or DownloadStatus.Skipped or DownloadStatus.Failed or DownloadStatus.Cancelled;
            vm.ApplyProgress(p);
            var isTerminal = p.Status is DownloadStatus.Completed or DownloadStatus.Skipped or DownloadStatus.Failed or DownloadStatus.Cancelled;

            // Automatically remove failed items from the visible download list when AutoRemoveFailedFromQueue is enabled
            if (p.Status == DownloadStatus.Failed && _settings.AutoRemoveFailedFromQueue)
            {
                Queue.Remove(vm);
                _itemLookup.Remove(vm.UniqueKey);
                if (!_archivedFailedItems.Any(f => f.UniqueKey.Equals(vm.UniqueKey, StringComparison.OrdinalIgnoreCase)))
                    _archivedFailedItems.Add(vm);
            }

            if (!wasTerminal && isTerminal)
            {
                incrementFinished();
                var total = totalProvider();
                var done = finishedProvider();
                if (scanningDoneProvider() && total > 0)
                {
                    IsIndeterminateProgress = false;
                    OverallProgress = Math.Min(100, done * 100.0 / total);
                    StatusMessage = $"Downloading... {done:N0}/{total:N0} ({CompletedCount:N0} saved, {SkippedCount:N0} skipped, {FailedCount:N0} failed)";
                }
                if (SelectedQueueFilter is QueueFilterMode.Completed or QueueFilterMode.Failed or QueueFilterMode.Queued)
                    _pendingQueueViewRefresh = true;
                if (!_statsCoalesceTimer.IsEnabled)
                    _statsCoalesceTimer.Start();

                if (p.Status == DownloadStatus.Completed)
                    EmitWebEvent("library");
            }

            EmitWebEvent("progress");
        });
    }

    private IProgress<TransferTelemetry> CreateTelemetryHandler()
    {
        return new Progress<TransferTelemetry>(t =>
        {
            if (IsPaused)
            {
                TelemetryText = "Paused";
                return;
            }

            var speed = FileNameHelper.FormatSpeed(t.BytesPerSecond);
            var total = FileNameHelper.FormatBytes(t.TotalBytesTransferred);
            var eta = t.EstimatedRemaining is { TotalSeconds: >= 1 } rem
                ? $"  •  ETA {(rem.TotalHours >= 1 ? rem.ToString(@"hh\:mm\:ss") : rem.ToString(@"mm\:ss"))}"
                : string.Empty;
            TelemetryText = $"{speed}  •  {total}{eta}";
        });
    }

    private void StartNewRunTokens(out CancellationToken ct, out PauseToken pauseToken)
    {
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        _pauseSource = new PauseTokenSource();
        IsPaused = false;
        ct = _activeCts.Token;
        pauseToken = _pauseSource.Token;
    }

    private void FinishRunTokens()
    {
        _statsCoalesceTimer.Stop();
        _pauseSource?.Resume();
        _pauseSource = null;
        IsPaused = false;
        TelemetryText = string.Empty;
        IsIndeterminateProgress = false;
        IsBusy = false;
        RefreshStats();
        if (_pendingQueueViewRefresh)
        {
            _pendingQueueViewRefresh = false;
            QueueView.Refresh();
        }
    }

    private void TogglePauseResume()
    {
        if (_pauseSource is null) return;
        if (_pauseSource.IsPaused)
        {
            _pauseSource.Resume();
            IsPaused = false;
            StatusMessage = "Resumed downloads...";
            AppendLog("Resumed operation.");
        }
        else
        {
            _pauseSource.Pause();
            IsPaused = true;
            TelemetryText = "Paused";
            StatusMessage = "Paused — click Resume to continue.";
            AppendLog("Paused operation.");
        }
    }

    private void CancelCurrentOperation()
    {
        _pauseSource?.Resume();
        if (_activeCts is not null && !_activeCts.IsCancellationRequested)
        {
            StatusMessage = "Cancelling...";
            _activeCts.Cancel();
        }
    }

    private bool CanAddCurrentToWatchlist() =>
        (ActiveSourceMode == SourceMode.Subreddit && !string.IsNullOrWhiteSpace(SubredditInput)) ||
        (ActiveSourceMode == SourceMode.User && !string.IsNullOrWhiteSpace(UsernameInput));

    private void AddCurrentSourceToWatchlist()
    {
        var entries = _watchlistStore.Load();
        WatchlistEntry? entry = null;

        if (ActiveSourceMode == SourceMode.Subreddit)
        {
            var sub = RedditUrlParser.NormalizeSubreddit(SubredditInput);
            if (!string.IsNullOrWhiteSpace(sub) &&
                !entries.Any(e => e.SourceMode == SourceMode.Subreddit && e.Target.Equals(sub, StringComparison.OrdinalIgnoreCase)))
            {
                entry = new WatchlistEntry
                {
                    SourceMode = SourceMode.Subreddit,
                    Target = sub,
                    Sort = SubredditSort,
                    Timeframe = SubredditTimeframe,
                    Limit = SubredditLimit,
                    IsUnlimited = IsSubredditUnlimited,
                    DeepSweep = SubredditDeepSweep
                };
            }
        }
        else if (ActiveSourceMode == SourceMode.User)
        {
            var user = RedditUrlParser.NormalizeUsername(UsernameInput);
            if (!string.IsNullOrWhiteSpace(user) &&
                !entries.Any(e => e.SourceMode == SourceMode.User && e.Target.Equals(user, StringComparison.OrdinalIgnoreCase)))
            {
                entry = new WatchlistEntry
                {
                    SourceMode = SourceMode.User,
                    Target = user,
                    Sort = UserSort,
                    Timeframe = UserTimeframe,
                    Limit = UserLimit,
                    IsUnlimited = IsUserUnlimited,
                    DeepSweep = UserDeepSweep
                };
            }
        }

        if (entry is not null)
        {
            entries.Add(entry);
            _ = _watchlistStore.SaveAsync(entries);
            RefreshWatchlistCount();
            StatusMessage = $"Added {entry.DisplayLabel} to Watchlist.";
            AppendLog(StatusMessage);
        }
        else
        {
            StatusMessage = "Already in Watchlist (or enter a subreddit/user first).";
        }
    }

    private void DispatchAddItemsToQueue(IReadOnlyList<MediaItem> items)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            AddItemsToQueueInternal(items);
        else
            dispatcher.Invoke(() => AddItemsToQueueInternal(items));
    }

    private List<MediaItem> DispatchAddItemsToQueueAndCollectRunnable(IReadOnlyList<MediaItem> items)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            return AddItemsToQueueInternal(items, includeAlreadyQueued: true);

        return dispatcher.Invoke(() => AddItemsToQueueInternal(items, includeAlreadyQueued: true));
    }

    private List<MediaItem> AddItemsToQueueInternal(IReadOnlyList<MediaItem> items, bool includeAlreadyQueued = false)
    {
        var runnable = new List<MediaItem>(items.Count);
        var newlyAdded = new List<MediaItemViewModel>();
        var preferPhotos = new Func<bool>(() => _settings.OpenImagesAndGifsInWindowsPhotos);

        foreach (var item in items)
        {
            if (_itemLookup.TryGetValue(item.UniqueKey, out var existing))
            {
                if (includeAlreadyQueued &&
                    existing.IsSelected &&
                    existing.Status is DownloadStatus.Queued or DownloadStatus.Failed or DownloadStatus.Cancelled)
                {
                    existing.ResetForRetry();
                    runnable.Add(existing.Item);
                }
                continue;
            }

            var vm = new MediaItemViewModel(item, preferPhotos, OnItemSelectionChanged);
            _itemLookup[item.UniqueKey] = vm;
            newlyAdded.Add(vm);
            runnable.Add(item);
        }

        if (newlyAdded.Count == 1)
            Queue.Add(newlyAdded[0]);
        else if (newlyAdded.Count > 1)
            Queue.AddRange(newlyAdded);

        if (newlyAdded.Count > 0)
            RefreshStats();

        return runnable;
    }

    private void OnItemSelectionChanged()
    {
        if (!_suppressSelectionStats)
            RefreshStats();
    }

    private bool FilterQueueItem(object obj)
    {
        if (obj is not MediaItemViewModel vm) return false;

        var matchesMode = SelectedQueueFilter switch
        {
            QueueFilterMode.Images => vm.Kind == MediaKind.Image,
            QueueFilterMode.Galleries => vm.Kind == MediaKind.GalleryImage || vm.Item.IsPartOfMultiItemGallery,
            QueueFilterMode.Videos => vm.Kind is MediaKind.Video or MediaKind.Gif,
            QueueFilterMode.Completed => vm.Status is DownloadStatus.Completed or DownloadStatus.Skipped,
            QueueFilterMode.Failed => vm.Status == DownloadStatus.Failed,
            QueueFilterMode.Queued => vm.Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Muxing,
            _ => true
        };

        if (!matchesMode) return false;

        if (!string.IsNullOrWhiteSpace(QueueSearchText))
        {
            var q = QueueSearchText.Trim();
            return vm.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   vm.Item.Subreddit.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   vm.Item.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   vm.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   (vm.Item.Flair?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);
        }

        return true;
    }

    private bool FilterLibraryItem(object obj)
    {
        if (obj is not MediaItemViewModel vm) return false;

        if (!string.IsNullOrWhiteSpace(SelectedLibrarySubreddit) &&
            !SelectedLibrarySubreddit.Equals("All Subreddits", StringComparison.OrdinalIgnoreCase))
        {
            if (!vm.SubredditDisplay.Equals(SelectedLibrarySubreddit, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(LibrarySearchText))
        {
            var q = LibrarySearchText.Trim();
            return vm.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   vm.Item.Subreddit.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   vm.Item.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   vm.FileName.Contains(q, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private void ApplyWallpaperPreset()
    {
        MinWidthText = "1920";
        MinHeightText = "1080";
        SelectedOrientation = OrientationFilter.Landscape;
        StatusMessage = "Applied 1080p Landscape Wallpaper filter.";
    }

    private void ClearSmartFilters()
    {
        MinScoreText = string.Empty;
        MaxAgeDaysText = string.Empty;
        MinWidthText = string.Empty;
        MinHeightText = string.Empty;
        SelectedOrientation = OrientationFilter.Any;
        IncludeKeywords = string.Empty;
        ExcludeKeywords = string.Empty;
        FlairFilter = string.Empty;
        StatusMessage = "Smart filters cleared.";
    }

    private void MaybeNotifyCompletion(string title, string body)
    {
        if (_settings.NotifyOnCompletion)
            NotificationRequested?.Invoke(title, body);
    }

    private void PasteFromClipboard()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                var clip = Clipboard.GetText().Trim();
                if (!string.IsNullOrWhiteSpace(clip))
                {
                    UrlsText = string.IsNullOrWhiteSpace(UrlsText)
                        ? clip
                        : $"{UrlsText.TrimEnd()}{Environment.NewLine}{clip}";
                }
            }
        }
        catch { }
    }

    private void SetSelectionAll(bool selected)
    {
        _suppressSelectionStats = true;
        try
        {
            foreach (MediaItemViewModel item in QueueView)
                item.IsSelected = selected;
        }
        finally
        {
            _suppressSelectionStats = false;
        }
        RefreshStats();
    }

    private void ClearCompleted()
    {
        // O(N) bulk ReplaceAll emits ONE single Reset instead of thousands of O(N²) RemoveAt shifts!
        var remaining = new List<MediaItemViewModel>(Queue.Count);
        var removedCount = 0;
        foreach (var vm in Queue)
        {
            if (vm.Status is DownloadStatus.Completed or DownloadStatus.Skipped)
            {
                _itemLookup.Remove(vm.UniqueKey);
                removedCount++;
            }
            else
            {
                remaining.Add(vm);
            }
        }

        if (removedCount == 0)
            return;

        Queue.ReplaceAll(remaining);
        RefreshStats();
        SavePendingQueueSnapshot();
        StatusMessage = $"Cleared {removedCount:N0} completed/skipped item(s) from queue.";
    }

    public void RemoveQueueItem(MediaItemViewModel vm)
    {
        if (IsBusy) return;
        Queue.Remove(vm);
        _itemLookup.Remove(vm.UniqueKey);
        RefreshStats();
        SavePendingQueueSnapshot();
    }

    private void ClearFailed()
    {
        var archivedCount = _archivedFailedItems.Count;
        _archivedFailedItems.Clear();

        var remaining = new List<MediaItemViewModel>(Queue.Count);
        var removedCount = 0;
        foreach (var vm in Queue)
        {
            if (vm.Status == DownloadStatus.Failed)
            {
                _itemLookup.Remove(vm.UniqueKey);
                removedCount++;
            }
            else
            {
                remaining.Add(vm);
            }
        }

        if (removedCount > 0)
            Queue.ReplaceAll(remaining);

        RefreshStats();
        SavePendingQueueSnapshot();
        if (removedCount + archivedCount > 0)
            StatusMessage = $"Cleared {removedCount + archivedCount:N0} failed item(s).";
    }

    private void ClearQueue()
    {
        Queue.Clear();
        _itemLookup.Clear();
        _archivedFailedItems.Clear();
        OverallProgress = 0;
        StatusMessage = "Queue cleared.";
        RefreshStats();
        _ = Task.Run(() => _queueStore.Clear());
    }

    private void BrowseOutputFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose Download Output Folder",
            InitialDirectory = Directory.Exists(OutputDirectory)
                ? OutputDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            OutputDirectory = dialog.FolderName;
    }

    private void OpenOutputFolder()
    {
        try
        {
            Directory.CreateDirectory(OutputDirectory);
            Process.Start(new ProcessStartInfo(OutputDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open folder: {ex.Message}";
        }
    }

    private void ApplyLimitPreset(object? parameter)
    {
        var raw = parameter?.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return;

        if (raw.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            switch (ActiveSourceMode)
            {
                case SourceMode.Subreddit: IsSubredditUnlimited = true; break;
                case SourceMode.User: IsUserUnlimited = true; break;
                case SourceMode.Personal: IsPersonalUnlimited = true; break;
                default: IsBatchListingUnlimited = true; break;
            }
            return;
        }

        if (!int.TryParse(raw, out var limit)) return;

        switch (ActiveSourceMode)
        {
            case SourceMode.Subreddit: IsSubredditUnlimited = false; SubredditLimit = limit; break;
            case SourceMode.User: IsUserUnlimited = false; UserLimit = limit; break;
            case SourceMode.Personal: IsPersonalUnlimited = false; PersonalLimit = limit; break;
            default: IsBatchListingUnlimited = false; BatchListingLimit = limit; break;
        }
    }

    private MediaFilterOptions BuildFilter() => new()
    {
        IncludeImages = IncludeImages,
        IncludeGalleries = IncludeGalleries,
        IncludeVideos = IncludeVideos,
        NsfwFilter = SelectedNsfwFilter,
        MinScore = TryParsePositiveInt(MinScoreText),
        MaxAgeDays = TryParsePositiveInt(MaxAgeDaysText),
        MinWidth = TryParsePositiveInt(MinWidthText),
        MinHeight = TryParsePositiveInt(MinHeightText),
        OrientationFilter = SelectedOrientation,
        IncludeKeywords = IncludeKeywords,
        ExcludeKeywords = ExcludeKeywords,
        FlairFilter = FlairFilter
    };

    private static int? TryParsePositiveInt(string? raw) =>
        int.TryParse(raw?.Trim(), out var v) && v > 0 ? v : null;

    private void SyncSettingsFromQuickControls()
    {
        _settings.OutputDirectory = OutputDirectory;
        _settings.FolderOrganization = SelectedOrganization;
        _settings.PutGalleriesInOwnFolder = PutGalleriesInOwnFolder;
        _settings.GroupUserDownloadsInUserFolder = GroupUserDownloadsInUserFolder;
        _settings.MaxConcurrency = MaxConcurrency;
        _settings.SkipExisting = SkipExisting;
        _settings.IncludeImages = IncludeImages;
        _settings.IncludeGalleries = IncludeGalleries;
        _settings.IncludeVideos = IncludeVideos;
        _settings.NsfwFilter = SelectedNsfwFilter;
        _settings.MinScore = TryParsePositiveInt(MinScoreText);
        _settings.MaxAgeDays = TryParsePositiveInt(MaxAgeDaysText);
        _settings.MinWidth = TryParsePositiveInt(MinWidthText);
        _settings.MinHeight = TryParsePositiveInt(MinHeightText);
        _settings.OrientationFilter = SelectedOrientation;
        _settings.IncludeKeywords = IncludeKeywords;
        _settings.ExcludeKeywords = ExcludeKeywords;
        _settings.FlairFilter = FlairFilter;
    }

    private void SaveQuickSettings()
    {
        SyncSettingsFromQuickControls();
        try { _settingsStore.Save(_settings); } catch { }
    }

    private void RefreshStats()
    {
        int selected = 0, completed = 0, skipped = 0, failed = _archivedFailedItems.Count;
        for (var i = 0; i < Queue.Count; i++)
        {
            var vm = Queue[i];
            if (vm.IsSelected) selected++;
            switch (vm.Status)
            {
                case DownloadStatus.Completed: completed++; break;
                case DownloadStatus.Skipped: skipped++; break;
                case DownloadStatus.Failed: failed++; break;
            }
        }

        _selectedCount = selected;
        _completedCount = completed;
        _skippedCount = skipped;
        _failedCount = failed;

        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CompletedCount));
        OnPropertyChanged(nameof(SkippedCount));
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(HasQueueItems));
        RaiseCommandStates();
        EmitWebEvent("queue");
        EmitWebEvent("status");
    }

    private void RaiseCommandStates()
    {
        ScanCommand.RaiseCanExecuteChanged();
        FetchAndDownloadCommand.RaiseCanExecuteChanged();
        DownloadSelectedCommand.RaiseCanExecuteChanged();
        RetryFailedCommand.RaiseCanExecuteChanged();
        SyncWatchlistCommand.RaiseCanExecuteChanged();
        PauseResumeCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        PasteClipboardCommand.RaiseCanExecuteChanged();
        ClearUrlsCommand.RaiseCanExecuteChanged();
        AddCurrentToWatchlistCommand.RaiseCanExecuteChanged();
        RefreshPersonalListsCommand.RaiseCanExecuteChanged();
        SelectAllCommand.RaiseCanExecuteChanged();
        SelectNoneCommand.RaiseCanExecuteChanged();
        ClearCompletedCommand.RaiseCanExecuteChanged();
        ClearFailedCommand.RaiseCanExecuteChanged();
        ClearQueueCommand.RaiseCanExecuteChanged();
        BrowseOutputFolderCommand.RaiseCanExecuteChanged();
    }

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            LogEntries.Add(line);
            while (LogEntries.Count > 500)
                LogEntries.RemoveAt(0);
        }
        else
        {
            dispatcher.InvokeAsync(() =>
            {
                LogEntries.Add(line);
                while (LogEntries.Count > 500)
                    LogEntries.RemoveAt(0);
            });
        }
        EmitWebEvent("log", line);
    }

    public void Dispose()
    {
        try { _webHost?.StopAsync().GetAwaiter().GetResult(); } catch { }
        try { _webHost?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        _webHost = null;
        _webBridge?.Dispose();
        _webBridge = null;

        _autoSyncTimer.Stop();
        _queueSearchDebounce.Stop();
        _librarySearchDebounce.Stop();
        _statsCoalesceTimer.Stop();
        _libraryLoadCts?.Cancel();
        _libraryLoadCts?.Dispose();
        SavePendingQueueSnapshot(synchronous: true);
        _pauseSource?.Resume();
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        _redditClient.Dispose();
        _downloader.Dispose();
        _historyStore.Dispose();
        _thumbnailLoader.Dispose();
    }
}
