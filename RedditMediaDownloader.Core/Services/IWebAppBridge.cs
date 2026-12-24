using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.Core.Services;

public sealed record WebBridgeEvent(string Type, object? Payload = null);

public sealed record WebActionResult(bool Success, string Message);

public sealed record WebStatusSnapshot(
    bool IsBusy,
    bool IsPaused,
    string StatusMessage,
    string TelemetryText,
    double OverallProgress,
    bool IsIndeterminate,
    int TotalQueue,
    int SelectedCount,
    int CompletedCount,
    int SkippedCount,
    int FailedCount,
    int LibraryCount,
    long LibraryTotalBytes,
    int WatchlistCount,
    bool IsFfmpegAvailable,
    string FfmpegBadgeText,
    string AuthBadgeText,
    string OutputDirectory,
    string Mode,
    string Platform,
    string Version);

public sealed record WebQueueItemDto(
    string UniqueKey,
    string PostId,
    string Title,
    string Subreddit,
    string Author,
    string FileName,
    string Kind,
    string KindBadge,
    bool IsNsfw,
    bool IsSelected,
    string Status,
    string StatusText,
    double ProgressPercent,
    string? LocalFilePath,
    bool CanOpenFile,
    string MediaUrl,
    string? ThumbnailUrl,
    string PostPermalink,
    int? Width,
    int? Height,
    int Score,
    string? Flair,
    int GalleryIndex,
    int GalleryTotal,
    string? ErrorMessage);

/// <summary>
/// Unified real-time application contract shared by both the embedded Desktop WPF host
/// and the standalone cross-platform Headless Server so Desktop and Web UI stay 100% in sync.
/// </summary>
public interface IWebAppBridge
{
    event Action<WebBridgeEvent>? EventPublished;

    string HostMode { get; }
    string AppVersion { get; }

    AppSettings GetSettings();
    DownloadHistoryStore HistoryStore { get; }
    WatchlistStore WatchlistStore { get; }
    RedditClient RedditClient { get; }

    WebStatusSnapshot GetStatus();
    IReadOnlyList<WebQueueItemDto> GetQueueSnapshot();
    string? TryResolveQueueFilePath(string uniqueKey);
    IReadOnlyList<string> GetLogs();

    Task<WebActionResult> SubmitUrlsAsync(string urlsText, int limit, bool unlimited, bool downloadImmediately);
    Task<WebActionResult> SubmitSubredditAsync(string subreddit, string? searchQuery, RedditSort sort, RedditTimeframe timeframe, int limit, bool unlimited, bool deepSweep, bool downloadImmediately);
    Task<WebActionResult> SubmitUserAsync(string username, RedditSort sort, RedditTimeframe timeframe, int limit, bool unlimited, bool deepSweep, bool downloadImmediately);
    Task<WebActionResult> StartDownloadSelectedAsync();
    Task<WebActionResult> RetryFailedAsync();
    void TogglePauseResume();
    void CancelOperation();
    void ClearCompleted();
    void ClearFailed();
    void ClearQueue();
    void RemoveQueueItem(string uniqueKey);
    void SetQueueItemSelected(string uniqueKey, bool isSelected);
    void SetAllQueueSelected(bool selected);

    IReadOnlyList<WatchlistEntry> GetWatchlist();
    Task SaveWatchlistAsync(IReadOnlyList<WatchlistEntry> entries);
    Task<WebActionResult> SyncWatchlistAsync(string? singleEntryId = null);

    void ApplySettings(AppSettings updated);
    Task<int> CleanEmptyFoldersAsync();
    Task<int> PruneMissingHistoryAsync();
    Task<WebActionResult> DeleteLibraryItemAsync(string uniqueKey);
}
