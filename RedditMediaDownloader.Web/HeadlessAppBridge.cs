using System.Runtime.InteropServices;
using System.Threading.Channels;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.Web;

/// <summary>
/// Full cross-platform standalone headless engine implementing IWebAppBridge
/// for Windows, Linux, and macOS (zero WPF dependencies).
/// </summary>
public sealed class HeadlessAppBridge : IWebAppBridge, IDisposable
{
    private sealed class QueueEntry
    {
        public required MediaItem Item { get; init; }
        public bool IsSelected { get; set; } = true;
        public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
        public double ProgressPercent { get; set; }
        public string StatusText { get; set; } = "Queued";
        public string? LocalFilePath { get; set; }
        public string? ErrorMessage { get; set; }
    }

    private readonly Lock _stateLock = new();
    private readonly SettingsStore _settingsStore;
    private readonly DownloadHistoryStore _historyStore;
    private readonly WatchlistStore _watchlistStore;
    private readonly QueuePersistenceStore _queueStore;
    private readonly RedditClient _redditClient = new();
    private readonly MediaDownloaderService _downloader;
    private readonly BandwidthThrottler _throttler;

    private readonly List<QueueEntry> _queue = [];
    private readonly Dictionary<string, QueueEntry> _lookup = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _logs = [];

    private AppSettings _settings;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _autoSyncCts;
    private PauseTokenSource? _pauseSource;

    private bool _isBusy;
    private bool _isPaused;
    private string _statusMessage = "Ready — Headless Server online.";
    private string _telemetryText = string.Empty;
    private double _overallProgress;
    private bool _isIndeterminate;
    private bool _isFfmpegAvailable;
    private string _ffmpegBadgeText = "FFmpeg: Checking...";

    public event Action<WebBridgeEvent>? EventPublished;

    public string HostMode => "Headless Server";
    public string AppVersion { get; }
    public string DataDirectory { get; }

    public DownloadHistoryStore HistoryStore => _historyStore;
    public WatchlistStore WatchlistStore => _watchlistStore;
    public RedditClient RedditClient => _redditClient;

    public HeadlessAppBridge(string? dataDirectory = null, string? outputDirectoryOverride = null, string appVersion = "3.4.0")
    {
        AppVersion = appVersion;
        DataDirectory = ResolveDataDirectory(dataDirectory);
        Directory.CreateDirectory(DataDirectory);

        _settingsStore = new SettingsStore(DataDirectory);
        _historyStore = new DownloadHistoryStore(DataDirectory);
        _watchlistStore = new WatchlistStore(DataDirectory);
        _queueStore = new QueuePersistenceStore(DataDirectory);

        _settings = _settingsStore.Load();
        if (!string.IsNullOrWhiteSpace(outputDirectoryOverride))
        {
            _settings.OutputDirectory = outputDirectoryOverride;
            _settingsStore.Save(_settings);
        }

        if (string.IsNullOrWhiteSpace(_settings.WebUiSessionSecret))
        {
            _settings.WebUiSessionSecret = WebAuthHelper.GenerateSessionSecret();
            _settingsStore.Save(_settings);
        }

        var imageProcessor = new CrossPlatformImageProcessor(() => _settings.FfmpegPath);
        _downloader = new MediaDownloaderService(_historyStore, imageProcessor);
        _throttler = new BandwidthThrottler(_settings.MaxBandwidthKBps);

        RestorePendingQueue();
        AppendLog($"Headless Server v{AppVersion} initialized (data: {DataDirectory}).");
        _ = Task.Run(() => MediaDownloaderService.SweepStaleStagingFiles());
        _ = RefreshFfmpegStatusAsync();
        ConfigureAutoSyncLoop();
    }

    public static string ResolveDataDirectory(string? customDir)
    {
        if (!string.IsNullOrWhiteSpace(customDir))
            return Path.GetFullPath(customDir);

        var envDir = Environment.GetEnvironmentVariable("RMD_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
            return Path.GetFullPath(envDir);

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            return Path.Combine(appData, "RedditMediaDownloader");

        return Path.Combine(AppContext.BaseDirectory, "data");
    }

    public AppSettings GetSettings()
    {
        lock (_stateLock)
            return _settings.Clone();
    }

    public WebStatusSnapshot GetStatus()
    {
        lock (_stateLock)
        {
            int selected = 0, completed = 0, skipped = 0, failed = 0;
            foreach (var q in _queue)
            {
                if (q.IsSelected) selected++;
                switch (q.Status)
                {
                    case DownloadStatus.Completed: completed++; break;
                    case DownloadStatus.Skipped: skipped++; break;
                    case DownloadStatus.Failed: failed++; break;
                }
            }

            var authBadge = _settings.IsSignedInUser
                ? $"u/{(string.IsNullOrWhiteSpace(_settings.OAuthUsername) ? "SignedIn" : _settings.OAuthUsername)}"
                : _settings.HasOAuthCredentials ? "Auth: OAuth2" : "Auth: Public";

            return new WebStatusSnapshot(
                IsBusy: _isBusy,
                IsPaused: _isPaused,
                StatusMessage: _statusMessage,
                TelemetryText: _telemetryText,
                OverallProgress: _overallProgress,
                IsIndeterminate: _isIndeterminate,
                TotalQueue: _queue.Count,
                SelectedCount: selected,
                CompletedCount: completed,
                SkippedCount: skipped,
                FailedCount: failed,
                LibraryCount: _historyStore.Count,
                LibraryTotalBytes: _historyStore.TotalBytesTracked,
                WatchlistCount: _watchlistStore.Load().Count(e => e.Enabled),
                IsFfmpegAvailable: _isFfmpegAvailable,
                FfmpegBadgeText: _ffmpegBadgeText,
                AuthBadgeText: authBadge,
                OutputDirectory: _settings.OutputDirectory,
                Mode: HostMode,
                Platform: $"{RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.OSArchitecture})",
                Version: AppVersion);
        }
    }

    public IReadOnlyList<WebQueueItemDto> GetQueueSnapshot()
    {
        lock (_stateLock)
            return _queue.Select(ToDto).ToList();
    }

    public string? TryResolveQueueFilePath(string uniqueKey)
    {
        lock (_stateLock)
            return _lookup.TryGetValue(uniqueKey, out var entry) ? entry.LocalFilePath : null;
    }

    public IReadOnlyList<string> GetLogs()
    {
        lock (_stateLock)
            return _logs.ToList();
    }

    public Task<WebActionResult> SubmitUrlsAsync(string urlsText, int limit, bool unlimited, bool downloadImmediately)
    {
        if (string.IsNullOrWhiteSpace(urlsText))
            return Task.FromResult(new WebActionResult(false, "Please provide at least one Reddit or media URL."));

        var urls = RedditUrlParser.SplitBatchInput(urlsText);
        if (urls.Count == 0)
            return Task.FromResult(new WebActionResult(false, "No valid URLs found."));

        if (!TryBeginBusy(downloadImmediately ? "Scanning & downloading URLs..." : "Scanning URLs..."))
            return Task.FromResult(new WebActionResult(false, "Another download or scan operation is already running."));

        var effLimit = unlimited ? 0 : Math.Clamp(limit, 1, 100000);
        _ = Task.Run(() => RunFetchOperationAsync(
            ct => FetchUrlsCoreAsync(urls, effLimit, downloadImmediately, ct),
            downloadImmediately));

        return Task.FromResult(new WebActionResult(true, $"Started {(downloadImmediately ? "download" : "scan")} for {urls.Count} URL(s)."));
    }

    public Task<WebActionResult> SubmitSubredditAsync(
        string subreddit,
        string? searchQuery,
        RedditSort sort,
        RedditTimeframe timeframe,
        int limit,
        bool unlimited,
        bool deepSweep,
        bool downloadImmediately)
    {
        var cleanSub = RedditUrlParser.NormalizeSubreddit(subreddit);
        if (string.IsNullOrWhiteSpace(cleanSub))
            return Task.FromResult(new WebActionResult(false, "Please enter a subreddit name."));

        if (!TryBeginBusy($"Fetching r/{cleanSub}..."))
            return Task.FromResult(new WebActionResult(false, "Another download or scan operation is already running."));

        int? effLimit = unlimited ? null : Math.Clamp(limit, 1, 100000);
        _ = Task.Run(() => RunFetchOperationAsync(
            ct => FetchSubredditCoreAsync(cleanSub, searchQuery, sort, timeframe, effLimit, deepSweep, downloadImmediately, ct),
            downloadImmediately));

        return Task.FromResult(new WebActionResult(true, $"Started {(downloadImmediately ? "download" : "scan")} for r/{cleanSub}."));
    }

    public Task<WebActionResult> SubmitUserAsync(
        string username,
        RedditSort sort,
        RedditTimeframe timeframe,
        int limit,
        bool unlimited,
        bool deepSweep,
        bool downloadImmediately)
    {
        var cleanUser = RedditUrlParser.NormalizeUsername(username);
        if (string.IsNullOrWhiteSpace(cleanUser))
            return Task.FromResult(new WebActionResult(false, "Please enter a Reddit username."));

        if (!TryBeginBusy($"Fetching u/{cleanUser}..."))
            return Task.FromResult(new WebActionResult(false, "Another download or scan operation is already running."));

        int? effLimit = unlimited ? null : Math.Clamp(limit, 1, 100000);
        _ = Task.Run(() => RunFetchOperationAsync(
            ct => FetchUserCoreAsync(cleanUser, sort, timeframe, effLimit, deepSweep, downloadImmediately, ct),
            downloadImmediately));

        return Task.FromResult(new WebActionResult(true, $"Started {(downloadImmediately ? "download" : "scan")} for u/{cleanUser}."));
    }

    public Task<WebActionResult> StartDownloadSelectedAsync()
    {
        List<QueueEntry> selected;
        lock (_stateLock)
        {
            if (_isBusy)
                return Task.FromResult(new WebActionResult(false, "Another operation is already running."));

            selected = _queue.Where(q => q.IsSelected && q.Status != DownloadStatus.Completed).ToList();
            if (selected.Count == 0)
                return Task.FromResult(new WebActionResult(false, "No selected queued items to download."));
        }

        if (!TryBeginBusy($"Downloading {selected.Count} item(s)..."))
            return Task.FromResult(new WebActionResult(false, "Another operation is already running."));

        _ = Task.Run(async () =>
        {
            try
            {
                await DownloadEntriesAsync(selected, _activeCts!.Token);
            }
            catch (OperationCanceledException)
            {
                SetStatus("Download cancelled.");
            }
            catch (Exception ex)
            {
                AppendLog($"Download error: {ex.Message}");
                SetStatus($"Error: {ex.Message}");
            }
            finally
            {
                EndBusy();
            }
        });

        return Task.FromResult(new WebActionResult(true, $"Downloading {selected.Count} selected item(s)."));
    }

    public Task<WebActionResult> RetryFailedAsync()
    {
        List<QueueEntry> failed;
        lock (_stateLock)
        {
            if (_isBusy)
                return Task.FromResult(new WebActionResult(false, "Another operation is already running."));

            failed = _queue.Where(q => q.Status == DownloadStatus.Failed).ToList();
            if (failed.Count == 0)
                return Task.FromResult(new WebActionResult(false, "No failed items to retry."));

            foreach (var f in failed)
            {
                f.Status = DownloadStatus.Queued;
                f.ProgressPercent = 0;
                f.StatusText = "Queued";
                f.ErrorMessage = null;
                f.IsSelected = true;
            }
        }

        Publish("queue");
        return StartDownloadSelectedAsync();
    }

    public void TogglePauseResume()
    {
        lock (_stateLock)
        {
            if (!_isBusy || _pauseSource is null) return;
            if (_isPaused)
            {
                _pauseSource.Resume();
                _isPaused = false;
                _statusMessage = "Resumed.";
            }
            else
            {
                _pauseSource.Pause();
                _isPaused = true;
                _statusMessage = "Paused.";
            }
        }
        Publish("status");
    }

    public void CancelOperation()
    {
        lock (_stateLock)
        {
            _pauseSource?.Resume();
            _isPaused = false;
            _activeCts?.Cancel();
            _statusMessage = "Cancelling...";
        }
        Publish("status");
    }

    public void ClearCompleted()
    {
        lock (_stateLock)
        {
            if (_isBusy) return;
            var kept = new List<QueueEntry>(_queue.Count);
            foreach (var q in _queue)
            {
                if (q.Status is DownloadStatus.Completed or DownloadStatus.Skipped)
                    _lookup.Remove(q.Item.UniqueKey);
                else
                    kept.Add(q);
            }
            _queue.Clear();
            _queue.AddRange(kept);
        }
        SavePendingQueueAsync();
        Publish("queue");
        Publish("status");
    }

    public void ClearFailed()
    {
        lock (_stateLock)
        {
            if (_isBusy) return;
            var kept = new List<QueueEntry>(_queue.Count);
            foreach (var q in _queue)
            {
                if (q.Status == DownloadStatus.Failed)
                    _lookup.Remove(q.Item.UniqueKey);
                else
                    kept.Add(q);
            }
            _queue.Clear();
            _queue.AddRange(kept);
        }
        SavePendingQueueAsync();
        Publish("queue");
        Publish("status");
    }

    public void ClearQueue()
    {
        lock (_stateLock)
        {
            if (_isBusy) return;
            _queue.Clear();
            _lookup.Clear();
            _overallProgress = 0;
            _statusMessage = "Queue cleared.";
        }
        _ = Task.Run(() => _queueStore.Clear());
        Publish("queue");
        Publish("status");
    }

    public void RemoveQueueItem(string uniqueKey)
    {
        lock (_stateLock)
        {
            if (_isBusy) return;
            if (_lookup.Remove(uniqueKey, out var entry))
                _queue.Remove(entry);
        }
        SavePendingQueueAsync();
        Publish("queue");
        Publish("status");
    }

    public void SetQueueItemSelected(string uniqueKey, bool isSelected)
    {
        lock (_stateLock)
        {
            if (_lookup.TryGetValue(uniqueKey, out var entry))
                entry.IsSelected = isSelected;
        }
        Publish("queue");
        Publish("status");
    }

    public void SetAllQueueSelected(bool selected)
    {
        lock (_stateLock)
        {
            foreach (var q in _queue)
                q.IsSelected = selected;
        }
        Publish("queue");
        Publish("status");
    }

    public IReadOnlyList<WatchlistEntry> GetWatchlist() => _watchlistStore.Load();

    public async Task SaveWatchlistAsync(IReadOnlyList<WatchlistEntry> entries)
    {
        await _watchlistStore.SaveAsync(entries);
        Publish("watchlist");
        Publish("status");
    }

    public Task<WebActionResult> SyncWatchlistAsync(string? singleEntryId = null)
    {
        var allEntries = _watchlistStore.Load();
        var targets = !string.IsNullOrWhiteSpace(singleEntryId)
            ? allEntries.Where(e => string.Equals(e.Id, singleEntryId, StringComparison.OrdinalIgnoreCase)).ToList()
            : allEntries.Where(e => e.Enabled).ToList();

        if (targets.Count == 0)
            return Task.FromResult(new WebActionResult(false, "No enabled Watchlist entries to sync."));

        if (!TryBeginBusy($"Syncing {targets.Count} watchlist item(s)..."))
            return Task.FromResult(new WebActionResult(false, "Another operation is already running."));

        _ = Task.Run(async () =>
        {
            try
            {
                var ct = _activeCts!.Token;
                var pauseToken = _pauseSource?.Token ?? PauseToken.None;
                var settings = GetSettings();
                var filter = BuildFilter(settings);

                foreach (var entry in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    SetStatus($"Syncing {entry.DisplayLabel}...");
                    int? limit = entry.IsUnlimited ? null : Math.Max(1, entry.Limit);
                    IReadOnlyList<MediaItem> found = entry.SourceMode == SourceMode.User
                        ? await _redditClient.FetchUserPostsAsync(entry.Target, entry.Sort, entry.Timeframe, limit, filter, settings, CreateScanProgressHandler(), AppendLog, ct, entry.DeepSweep, pauseToken: pauseToken)
                        : await _redditClient.FetchSubredditAsync(entry.Target, entry.Sort, entry.Timeframe, limit, filter, settings, CreateScanProgressHandler(), AppendLog, ct, entry.DeepSweep, pauseToken: pauseToken);

                    entry.LastSyncedUtc = DateTimeOffset.UtcNow;
                    entry.LastMediaFound = found.Count;

                    var added = MergeItemsIntoQueue(found);
                    if (added.Count > 0)
                        await DownloadEntriesAsync(added, ct);
                }

                await _watchlistStore.SaveAsync(allEntries);
                Publish("watchlist");
                SetStatus($"Watchlist sync complete ({targets.Count} source(s)).");
            }
            catch (OperationCanceledException)
            {
                SetStatus("Watchlist sync cancelled.");
            }
            catch (Exception ex)
            {
                AppendLog($"Watchlist sync error: {ex.Message}");
                SetStatus($"Watchlist sync error: {ex.Message}");
            }
            finally
            {
                EndBusy();
            }
        });

        return Task.FromResult(new WebActionResult(true, $"Syncing {targets.Count} watchlist item(s)."));
    }

    public void ApplySettings(AppSettings updated)
    {
        lock (_stateLock)
        {
            _settings = updated.Clone();
            if (string.IsNullOrWhiteSpace(_settings.WebUiSessionSecret))
                _settings.WebUiSessionSecret = WebAuthHelper.GenerateSessionSecret();
            _settingsStore.Save(_settings);
            _throttler.SetLimitKBps(_settings.MaxBandwidthKBps);
        }

        ConfigureAutoSyncLoop();
        _ = RefreshFfmpegStatusAsync();
        AppendLog("Settings updated.");
        Publish("settings");
        Publish("status");
    }

    public Task<int> CleanEmptyFoldersAsync()
    {
        var root = GetSettings().OutputDirectory;
        return Task.Run(() =>
        {
            var removed = FileNameHelper.DeleteEmptySubfolders(root);
            AppendLog($"Cleaned {removed:N0} empty folder(s) under '{root}'.");
            return removed;
        });
    }

    public Task<int> PruneMissingHistoryAsync()
    {
        return Task.Run(() =>
        {
            var removed = _historyStore.PruneMissingFiles();
            AppendLog($"Pruned {removed:N0} missing file reference(s) from history.");
            Publish("library");
            Publish("status");
            return removed;
        });
    }

    public Task<WebActionResult> DeleteLibraryItemAsync(string uniqueKey)
    {
        var rec = _historyStore.TryGetRecordByKey(uniqueKey);
        if (rec is null || string.IsNullOrWhiteSpace(rec.LocalPath))
            return Task.FromResult(new WebActionResult(false, "Item not found in library."));

        var path = rec.LocalPath;
        var fileName = Path.GetFileName(path);
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            _historyStore.RemoveRecordByPath(path);

            lock (_stateLock)
            {
                var qMatch = _queue.FirstOrDefault(q =>
                    string.Equals(q.LocalFilePath, path, StringComparison.OrdinalIgnoreCase));
                if (qMatch is not null && !_isBusy)
                {
                    _queue.Remove(qMatch);
                    _lookup.Remove(qMatch.Item.UniqueKey);
                }
            }

            AppendLog($"Deleted {fileName} from disk.");
            Publish("library");
            Publish("queue");
            Publish("status");
            return Task.FromResult(new WebActionResult(true, $"Deleted {fileName}."));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new WebActionResult(false, $"Could not delete file: {ex.Message}"));
        }
    }

    // --- Internal Execution Engine ---

    private bool TryBeginBusy(string message)
    {
        lock (_stateLock)
        {
            if (_isBusy) return false;
            _isBusy = true;
            _isPaused = false;
            _isIndeterminate = true;
            _overallProgress = 0;
            _telemetryText = string.Empty;
            _statusMessage = message;
            _activeCts?.Dispose();
            _activeCts = new CancellationTokenSource();
            _pauseSource = new PauseTokenSource();
        }
        Publish("status");
        return true;
    }

    private void EndBusy()
    {
        lock (_stateLock)
        {
            _isBusy = false;
            _isPaused = false;
            _isIndeterminate = false;
            _telemetryText = string.Empty;
            _pauseSource?.Resume();
            _pauseSource = null;
        }
        SavePendingQueueAsync();
        Publish("queue");
        Publish("library");
        Publish("status");
    }

    private void SetStatus(string msg)
    {
        lock (_stateLock)
            _statusMessage = msg;
        Publish("status");
    }

    private async Task RunFetchOperationAsync(Func<CancellationToken, Task> body, bool downloadImmediately)
    {
        try
        {
            await body(_activeCts!.Token);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Operation cancelled.");
        }
        catch (Exception ex)
        {
            AppendLog($"Error: {ex.Message}");
            SetStatus($"Error: {ex.Message}");
        }
        finally
        {
            EndBusy();
        }
    }

    private async Task FetchUrlsCoreAsync(IReadOnlyList<string> urls, int limit, bool downloadImmediately, CancellationToken ct)
    {
        var settings = GetSettings();
        var filter = BuildFilter(settings);
        var pauseToken = _pauseSource?.Token ?? PauseToken.None;
        int? listingLimit = limit <= 0 ? null : limit;

        var discovered = await _redditClient.FetchFromUrlsAsync(
            urls, listingLimit, filter, settings, CreateScanProgressHandler(), AppendLog, ct,
            deepSweepAllSorts: false, onBatchFound: null, pauseToken: pauseToken);

        var entries = MergeItemsIntoQueue(discovered);
        SetStatus($"Found {discovered.Count} media item(s).");
        Publish("queue");

        if (downloadImmediately && entries.Count > 0)
            await DownloadEntriesAsync(entries, ct);
    }

    private async Task FetchSubredditCoreAsync(
        string subreddit,
        string? searchQuery,
        RedditSort sort,
        RedditTimeframe timeframe,
        int? limit,
        bool deepSweep,
        bool downloadImmediately,
        CancellationToken ct)
    {
        var settings = GetSettings();
        var filter = BuildFilter(settings);
        var pauseToken = _pauseSource?.Token ?? PauseToken.None;

        if (downloadImmediately && limit is null)
        {
            await RunStreamingDownloadAsync(
                (onBatch, token) => _redditClient.FetchSubredditAsync(
                    subreddit, sort, timeframe, null, filter, settings, CreateScanProgressHandler(), AppendLog,
                    token, deepSweep, onBatch, pauseToken, searchQuery),
                ct);
            return;
        }

        var items = await _redditClient.FetchSubredditAsync(
            subreddit, sort, timeframe, limit, filter, settings, CreateScanProgressHandler(), AppendLog,
            ct, deepSweep, null, pauseToken, searchQuery);
        var entries = MergeItemsIntoQueue(items);
        SetStatus($"Found {items.Count} media item(s) in r/{subreddit}.");
        Publish("queue");

        if (downloadImmediately && entries.Count > 0)
            await DownloadEntriesAsync(entries, ct);
    }

    private async Task FetchUserCoreAsync(
        string username,
        RedditSort sort,
        RedditTimeframe timeframe,
        int? limit,
        bool deepSweep,
        bool downloadImmediately,
        CancellationToken ct)
    {
        var settings = GetSettings();
        var filter = BuildFilter(settings);
        var pauseToken = _pauseSource?.Token ?? PauseToken.None;

        if (downloadImmediately && limit is null)
        {
            await RunStreamingDownloadAsync(
                (onBatch, token) => _redditClient.FetchUserPostsAsync(
                    username, sort, timeframe, null, filter, settings, CreateScanProgressHandler(), AppendLog,
                    token, deepSweep, onBatch, pauseToken),
                ct);
            return;
        }

        var items = await _redditClient.FetchUserPostsAsync(
            username, sort, timeframe, limit, filter, settings, CreateScanProgressHandler(), AppendLog,
            ct, deepSweep, null, pauseToken);
        var entries = MergeItemsIntoQueue(items);
        SetStatus($"Found {items.Count} media item(s) for u/{username}.");
        Publish("queue");

        if (downloadImmediately && entries.Count > 0)
            await DownloadEntriesAsync(entries, ct);
    }

    private async Task RunStreamingDownloadAsync(
        Func<Action<IReadOnlyList<MediaItem>>, CancellationToken, Task<IReadOnlyList<MediaItem>>> producer,
        CancellationToken ct)
    {
        var settings = GetSettings();
        var pauseToken = _pauseSource?.Token ?? PauseToken.None;
        var channel = Channel.CreateUnbounded<MediaItem>();
        var progress = CreateProgressHandler();
        var telemetry = CreateTelemetryHandler();

        var consumerTask = _downloader.DownloadStreamAsync(
            channel.Reader, settings, progress, AppendLog, ct, pauseToken, _throttler, telemetry);

        try
        {
            await producer(batch =>
            {
                var added = MergeItemsIntoQueue(batch);
                Publish("queue");
                foreach (var entry in added)
                    channel.Writer.TryWrite(entry.Item);
            }, ct);
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        await consumerTask;
        SetStatus("Streaming download complete.");
    }

    private async Task DownloadEntriesAsync(List<QueueEntry> entries, CancellationToken ct)
    {
        var settings = GetSettings();
        var pauseToken = _pauseSource?.Token ?? PauseToken.None;
        lock (_stateLock)
            _isIndeterminate = false;

        var items = entries.Select(e => e.Item).ToList();
        var completed = 0;
        var total = items.Count;

        var progress = new Progress<DownloadItemProgress>(p =>
        {
            ApplyItemProgress(p);
            if (p.Status is DownloadStatus.Completed or DownloadStatus.Skipped or DownloadStatus.Failed)
            {
                var done = Interlocked.Increment(ref completed);
                lock (_stateLock)
                    _overallProgress = total > 0 ? Math.Clamp(done * 100.0 / total, 0, 100) : 100;
            }
        });

        await _downloader.DownloadBatchAsync(items, settings, progress, AppendLog, ct, pauseToken, _throttler, CreateTelemetryHandler());
        SetStatus($"Finished processing {total} item(s).");
    }

    private IProgress<ScanProgress> CreateScanProgressHandler() =>
        new Progress<ScanProgress>(p =>
        {
            lock (_stateLock)
                _statusMessage = p.Message;
            Publish("status");
        });

    private IProgress<DownloadItemProgress> CreateProgressHandler() =>
        new Progress<DownloadItemProgress>(ApplyItemProgress);

    private IProgress<TransferTelemetry> CreateTelemetryHandler() =>
        new Progress<TransferTelemetry>(t =>
        {
            lock (_stateLock)
            {
                var eta = t.EstimatedRemaining is TimeSpan rem && rem.TotalSeconds >= 1
                    ? $"  •  ETA {(rem.TotalHours >= 1 ? rem.ToString(@"hh\:mm\:ss") : rem.ToString(@"mm\:ss"))}"
                    : string.Empty;
                _telemetryText = $"{FileNameHelper.FormatSpeed(t.BytesPerSecond)}  •  {FileNameHelper.FormatBytes(t.TotalBytesTransferred)}  •  {t.ActiveWorkers} workers{eta}";
            }
            Publish("progress");
        });

    private void ApplyItemProgress(DownloadItemProgress p)
    {
        var libraryChanged = false;
        lock (_stateLock)
        {
            if (_lookup.TryGetValue(p.UniqueKey, out var entry))
            {
                entry.Status = p.Status;
                entry.ProgressPercent = p.ProgressPercent;
                entry.StatusText = p.StatusText;
                if (!string.IsNullOrWhiteSpace(p.LocalFilePath))
                    entry.LocalFilePath = p.LocalFilePath;
                entry.ErrorMessage = p.ErrorMessage;

                if (p.Status == DownloadStatus.Failed && _settings.AutoRemoveFailedFromQueue)
                {
                    _queue.Remove(entry);
                    _lookup.Remove(p.UniqueKey);
                }
            }

            if (p.Status == DownloadStatus.Completed)
                libraryChanged = true;
        }

        Publish("progress");
        if (libraryChanged)
            Publish("library");
    }

    private List<QueueEntry> MergeItemsIntoQueue(IReadOnlyList<MediaItem> items)
    {
        var added = new List<QueueEntry>();
        lock (_stateLock)
        {
            foreach (var item in items)
            {
                if (_lookup.TryGetValue(item.UniqueKey, out var existing))
                {
                    if (existing.Status != DownloadStatus.Completed)
                        added.Add(existing);
                    continue;
                }

                var entry = new QueueEntry { Item = item };
                _lookup[item.UniqueKey] = entry;
                _queue.Add(entry);
                added.Add(entry);
            }
        }
        return added;
    }

    private void RestorePendingQueue()
    {
        if (!_settings.PersistPendingQueue) return;
        var pending = _queueStore.LoadPending();
        if (pending.Count > 0)
            MergeItemsIntoQueue(pending);
    }

    private void SavePendingQueueAsync()
    {
        if (!_settings.PersistPendingQueue)
        {
            _ = Task.Run(() => _queueStore.Clear());
            return;
        }

        List<MediaItem> pending;
        lock (_stateLock)
        {
            pending = _queue
                .Where(q => q.Status is DownloadStatus.Queued or DownloadStatus.Cancelled)
                .Select(q => q.Item)
                .ToList();
        }

        _ = Task.Run(() => { try { _queueStore.SavePending(pending); } catch { } });
    }

    private async Task RefreshFfmpegStatusAsync()
    {
        var status = await FfmpegMuxer.CheckAvailabilityAsync(GetSettings().FfmpegPath);
        lock (_stateLock)
        {
            _isFfmpegAvailable = status.IsAvailable;
            _ffmpegBadgeText = status.IsAvailable ? "FFmpeg: Ready" : "FFmpeg: Missing";
        }
        AppendLog(status.IsAvailable ? $"FFmpeg detected: {status.ResolvedPath}" : "FFmpeg not found.");
        Publish("status");
    }

    private void ConfigureAutoSyncLoop()
    {
        _autoSyncCts?.Cancel();
        _autoSyncCts?.Dispose();
        _autoSyncCts = null;

        var hours = GetSettings().AutoSyncWatchlistIntervalHours;
        if (hours <= 0)
            return;

        _autoSyncCts = new CancellationTokenSource();
        var ct = _autoSyncCts.Token;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromHours(hours));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!GetStatus().IsBusy)
                    await SyncWatchlistAsync();
            }
        }, ct);
    }

    private static MediaFilterOptions BuildFilter(AppSettings s) => new()
    {
        IncludeImages = s.IncludeImages,
        IncludeGalleries = s.IncludeGalleries,
        IncludeVideos = s.IncludeVideos,
        NsfwFilter = s.NsfwFilter,
        MinScore = s.MinScore,
        MaxAgeDays = s.MaxAgeDays,
        MinWidth = s.MinWidth,
        MinHeight = s.MinHeight,
        OrientationFilter = s.OrientationFilter,
        IncludeKeywords = s.IncludeKeywords,
        ExcludeKeywords = s.ExcludeKeywords,
        FlairFilter = s.FlairFilter
    };

    private static WebQueueItemDto ToDto(QueueEntry q) => new(
        UniqueKey: q.Item.UniqueKey,
        PostId: q.Item.PostId,
        Title: q.Item.PostTitle,
        Subreddit: $"r/{q.Item.Subreddit}",
        Author: $"u/{q.Item.Author}",
        FileName: q.Item.SuggestedFileName,
        Kind: q.Item.Kind.ToString(),
        KindBadge: q.Item.Kind switch
        {
            MediaKind.Image => "IMG",
            MediaKind.GalleryImage => q.Item.GalleryTotal > 1 ? $"GAL {q.Item.GalleryIndex}/{q.Item.GalleryTotal}" : "GAL",
            MediaKind.Video => "VID",
            MediaKind.Gif => "GIF",
            _ => "MEDIA"
        },
        IsNsfw: q.Item.IsNsfw,
        IsSelected: q.IsSelected,
        Status: q.Status.ToString(),
        StatusText: q.StatusText,
        ProgressPercent: q.ProgressPercent,
        LocalFilePath: q.LocalFilePath,
        CanOpenFile: !string.IsNullOrWhiteSpace(q.LocalFilePath) && q.Status is DownloadStatus.Completed or DownloadStatus.Skipped,
        MediaUrl: q.Item.MediaUrl,
        ThumbnailUrl: q.Item.ThumbnailUrl,
        PostPermalink: q.Item.PostPermalink,
        Width: q.Item.Width,
        Height: q.Item.Height,
        Score: q.Item.Score,
        Flair: q.Item.Flair,
        GalleryIndex: q.Item.GalleryIndex,
        GalleryTotal: q.Item.GalleryTotal,
        ErrorMessage: q.ErrorMessage);

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        lock (_stateLock)
        {
            _logs.Add(line);
            while (_logs.Count > 500)
                _logs.RemoveAt(0);
        }
        Publish("log", line);
    }

    private void Publish(string type, object? payload = null)
    {
        try { EventPublished?.Invoke(new WebBridgeEvent(type, payload)); } catch { }
    }

    public void Dispose()
    {
        _autoSyncCts?.Cancel();
        _autoSyncCts?.Dispose();
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        _pauseSource?.Resume();

        if (_settings.PersistPendingQueue)
        {
            try
            {
                List<MediaItem> pending;
                lock (_stateLock)
                {
                    pending = _queue
                        .Where(q => q.Status is DownloadStatus.Queued or DownloadStatus.Cancelled)
                        .Select(q => q.Item)
                        .ToList();
                }
                _queueStore.SavePending(pending);
            }
            catch { }
        }

        _redditClient.Dispose();
        _downloader.Dispose();
        _historyStore.Dispose();
    }
}
