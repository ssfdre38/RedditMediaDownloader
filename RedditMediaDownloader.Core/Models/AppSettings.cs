namespace RedditMediaDownloader.Core.Models;

public sealed class AppSettings
{
    public string OutputDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        "RedditMediaDownloader");

    public FolderOrganization FolderOrganization { get; set; } = FolderOrganization.SmartBySource;

    public string CustomPathTemplate { get; set; } = "{subreddit}\\{year}-{month}\\{post_id}_{title}";

    public bool PutGalleriesInOwnFolder { get; set; } = true;

    public bool GroupUserDownloadsInUserFolder { get; set; } = true;

    public int MaxConcurrency { get; set; } = 4;

    public int MaxBandwidthKBps { get; set; } = 0; // 0 = unlimited

    public bool SkipExisting { get; set; } = true;

    public bool UseHistoryTracking { get; set; } = true;

    public bool EnableContentHashDeduplication { get; set; } = true;

    public bool EnablePerceptualDeduplication { get; set; } = true;

    public bool UpgradeLowerResVisualDuplicates { get; set; } = true;

    public WebpConversionMode WebpConversionMode { get; set; } = WebpConversionMode.KeepOriginal;

    public bool EmbedMp4Metadata { get; set; } = true;

    public bool PersistPendingQueue { get; set; } = true;

    public bool AutoRemoveFailedFromQueue { get; set; } = true;

    public int AutoSyncWatchlistIntervalHours { get; set; } = 0; // 0 = Off

    public string IncludeKeywords { get; set; } = string.Empty;

    public string ExcludeKeywords { get; set; } = string.Empty;

    public string FlairFilter { get; set; } = string.Empty;

    public bool PreservePostTimestamps { get; set; } = true;

    public double? SavedWindowWidth { get; set; }
    public double? SavedWindowHeight { get; set; }
    public double? SavedWindowLeft { get; set; }
    public double? SavedWindowTop { get; set; }
    public bool SavedWindowMaximized { get; set; }

    public double? ViewerWindowWidth { get; set; }
    public double? ViewerWindowHeight { get; set; }
    public double? ViewerWindowLeft { get; set; }
    public double? ViewerWindowTop { get; set; }
    public bool ViewerWindowMaximized { get; set; }
    public double ViewerVolume { get; set; } = 0.85;
    public bool ViewerMuted { get; set; }
    public int ViewerSlideshowSeconds { get; set; } = 5;
    public bool ViewerShowFilmstripForAll { get; set; }

    public bool OpenMediaInBuiltInViewer { get; set; } = true;

    public bool OpenImagesAndGifsInWindowsPhotos { get; set; } = true;

    public bool MinimizeToTray { get; set; } = false;

    public bool NotifyOnCompletion { get; set; } = true;

    public bool EnableExternalHostResolvers { get; set; } = true;

    public string UserAgent { get; set; } = "windows:RedditMediaDownloader:v2.0.0 (by /u/dotnet_desktop_app)";

    public string FfmpegPath { get; set; } = string.Empty;

    public string OAuthClientId { get; set; } = string.Empty;

    public string OAuthClientSecret { get; set; } = string.Empty;

    public string EncryptedOAuthClientSecret { get; set; } = string.Empty;

    public string EncryptedOAuthRefreshToken { get; set; } = string.Empty;

    public string OAuthUsername { get; set; } = string.Empty;

    public int OAuthRedirectPort { get; set; } = 65010;

    public string OAuthDeviceId { get; set; } = Guid.NewGuid().ToString();

    public int RequestDelayMs { get; set; } = 1100;

    public bool IncludeImages { get; set; } = true;

    public bool IncludeGalleries { get; set; } = true;

    public bool IncludeVideos { get; set; } = true;

    public NsfwFilter NsfwFilter { get; set; } = NsfwFilter.All;

    public int? MinScore { get; set; }

    public int? MaxAgeDays { get; set; }

    public int? MinWidth { get; set; }

    public int? MinHeight { get; set; }

    public OrientationFilter OrientationFilter { get; set; } = OrientationFilter.Any;

    public int DefaultPostLimit { get; set; } = 50;

    public bool HasOAuthCredentials => !string.IsNullOrWhiteSpace(OAuthClientId);

    public bool IsSignedInUser =>
        !string.IsNullOrWhiteSpace(OAuthClientId) &&
        !string.IsNullOrWhiteSpace(EncryptedOAuthRefreshToken);

    public AppSettings Clone() => new()
    {
        OutputDirectory = OutputDirectory,
        FolderOrganization = FolderOrganization,
        CustomPathTemplate = CustomPathTemplate,
        PutGalleriesInOwnFolder = PutGalleriesInOwnFolder,
        GroupUserDownloadsInUserFolder = GroupUserDownloadsInUserFolder,
        MaxConcurrency = MaxConcurrency,
        MaxBandwidthKBps = MaxBandwidthKBps,
        SkipExisting = SkipExisting,
        UseHistoryTracking = UseHistoryTracking,
        EnableContentHashDeduplication = EnableContentHashDeduplication,
        EnablePerceptualDeduplication = EnablePerceptualDeduplication,
        UpgradeLowerResVisualDuplicates = UpgradeLowerResVisualDuplicates,
        WebpConversionMode = WebpConversionMode,
        EmbedMp4Metadata = EmbedMp4Metadata,
        PersistPendingQueue = PersistPendingQueue,
        AutoRemoveFailedFromQueue = AutoRemoveFailedFromQueue,
        AutoSyncWatchlistIntervalHours = AutoSyncWatchlistIntervalHours,
        IncludeKeywords = IncludeKeywords,
        ExcludeKeywords = ExcludeKeywords,
        FlairFilter = FlairFilter,
        PreservePostTimestamps = PreservePostTimestamps,
        SavedWindowWidth = SavedWindowWidth,
        SavedWindowHeight = SavedWindowHeight,
        SavedWindowLeft = SavedWindowLeft,
        SavedWindowTop = SavedWindowTop,
        SavedWindowMaximized = SavedWindowMaximized,
        ViewerWindowWidth = ViewerWindowWidth,
        ViewerWindowHeight = ViewerWindowHeight,
        ViewerWindowLeft = ViewerWindowLeft,
        ViewerWindowTop = ViewerWindowTop,
        ViewerWindowMaximized = ViewerWindowMaximized,
        ViewerVolume = ViewerVolume,
        ViewerMuted = ViewerMuted,
        ViewerSlideshowSeconds = ViewerSlideshowSeconds,
        ViewerShowFilmstripForAll = ViewerShowFilmstripForAll,
        OpenMediaInBuiltInViewer = OpenMediaInBuiltInViewer,
        OpenImagesAndGifsInWindowsPhotos = OpenImagesAndGifsInWindowsPhotos,
        MinimizeToTray = MinimizeToTray,
        NotifyOnCompletion = NotifyOnCompletion,
        EnableExternalHostResolvers = EnableExternalHostResolvers,
        UserAgent = UserAgent,
        FfmpegPath = FfmpegPath,
        OAuthClientId = OAuthClientId,
        OAuthClientSecret = OAuthClientSecret,
        EncryptedOAuthClientSecret = EncryptedOAuthClientSecret,
        EncryptedOAuthRefreshToken = EncryptedOAuthRefreshToken,
        OAuthUsername = OAuthUsername,
        OAuthRedirectPort = OAuthRedirectPort,
        OAuthDeviceId = OAuthDeviceId,
        RequestDelayMs = RequestDelayMs,
        IncludeImages = IncludeImages,
        IncludeGalleries = IncludeGalleries,
        IncludeVideos = IncludeVideos,
        NsfwFilter = NsfwFilter,
        MinScore = MinScore,
        MaxAgeDays = MaxAgeDays,
        MinWidth = MinWidth,
        MinHeight = MinHeight,
        OrientationFilter = OrientationFilter,
        DefaultPostLimit = DefaultPostLimit
    };
}
