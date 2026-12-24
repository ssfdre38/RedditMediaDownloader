using System.Runtime.InteropServices;
using System.Windows;
using RedditMediaDownloader.App.ViewModels;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.App.Infrastructure;

/// <summary>
/// Real-time bridge wiring the embedded Kestrel Web UI directly into the live WPF MainViewModel.
/// Any action triggered from Desktop updates Web UI via SSE; any action from Web UI mutates MainViewModel live!
/// </summary>
public sealed class DesktopWebBridge : IWebAppBridge, IDisposable
{
    private readonly MainViewModel _vm;

    public event Action<WebBridgeEvent>? EventPublished;

    public string HostMode => "Desktop + Web UI";
    public string AppVersion => "3.4.1";

    public DownloadHistoryStore HistoryStore => _vm.HistoryStore;
    public WatchlistStore WatchlistStore => _vm.WatchlistStore;
    public RedditClient RedditClient => _vm.RedditClient;

    public DesktopWebBridge(MainViewModel vm)
    {
        _vm = vm;
        _vm.WebEventEmitted += OnVmWebEvent;
    }

    private void OnVmWebEvent(WebBridgeEvent evt)
    {
        try { EventPublished?.Invoke(evt); } catch { }
    }

    private static T OnUi<T>(Func<T> func)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess())
            return func();
        return disp.Invoke(func);
    }

    private static Task<T> OnUiAsync<T>(Func<T> func)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess())
            return Task.FromResult(func());
        return disp.InvokeAsync(func).Task;
    }

    private static Task OnUiAsync(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return disp.InvokeAsync(action).Task;
    }

    public AppSettings GetSettings() => OnUi(() => _vm.Settings.Clone());

    public WebStatusSnapshot GetStatus() => OnUi(() => new WebStatusSnapshot(
        IsBusy: _vm.IsBusy,
        IsPaused: _vm.IsPaused,
        StatusMessage: _vm.StatusMessage,
        TelemetryText: _vm.TelemetryText,
        OverallProgress: _vm.OverallProgress,
        IsIndeterminate: _vm.IsIndeterminateProgress,
        TotalQueue: _vm.TotalCount,
        SelectedCount: _vm.SelectedCount,
        CompletedCount: _vm.CompletedCount,
        SkippedCount: _vm.SkippedCount,
        FailedCount: _vm.FailedCount,
        LibraryCount: _vm.HistoryStore.Count,
        LibraryTotalBytes: _vm.HistoryStore.TotalBytesTracked,
        WatchlistCount: _vm.WatchlistCount,
        IsFfmpegAvailable: _vm.IsFfmpegAvailable,
        FfmpegBadgeText: _vm.FfmpegBadgeText,
        AuthBadgeText: _vm.AuthBadgeText,
        OutputDirectory: _vm.OutputDirectory,
        Mode: HostMode,
        Platform: $"{RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.OSArchitecture})",
        Version: AppVersion));

    public IReadOnlyList<WebQueueItemDto> GetQueueSnapshot() => OnUi(() =>
        _vm.Queue.Select(q => new WebQueueItemDto(
            UniqueKey: q.UniqueKey,
            PostId: q.Item.PostId,
            Title: q.Title,
            Subreddit: q.SubredditDisplay,
            Author: q.AuthorDisplay,
            FileName: q.FileName,
            Kind: q.Kind.ToString(),
            KindBadge: q.KindBadge,
            IsNsfw: q.IsNsfw,
            IsSelected: q.IsSelected,
            Status: q.Status.ToString(),
            StatusText: q.StatusText,
            ProgressPercent: q.ProgressPercent,
            LocalFilePath: q.LocalFilePath,
            CanOpenFile: q.CanOpenFile,
            MediaUrl: q.Item.MediaUrl,
            ThumbnailUrl: q.Item.ThumbnailUrl,
            PostPermalink: q.Item.PostPermalink,
            Width: q.Item.Width,
            Height: q.Item.Height,
            Score: q.Item.Score,
            Flair: q.Item.Flair,
            GalleryIndex: q.Item.GalleryIndex,
            GalleryTotal: q.Item.GalleryTotal,
            ErrorMessage: q.ErrorMessage)).ToList());

    public string? TryResolveQueueFilePath(string uniqueKey) => OnUi(() =>
        _vm.Queue.FirstOrDefault(q => string.Equals(q.UniqueKey, uniqueKey, StringComparison.OrdinalIgnoreCase))?.LocalFilePath);

    public IReadOnlyList<string> GetLogs() => OnUi(() => _vm.LogEntries.ToList());

    public Task<WebActionResult> SubmitUrlsAsync(string urlsText, int limit, bool unlimited, bool downloadImmediately) =>
        OnUiAsync(() => _vm.WebSubmitUrls(urlsText, limit, unlimited, downloadImmediately));

    public Task<WebActionResult> SubmitSubredditAsync(
        string subreddit,
        string? searchQuery,
        RedditSort sort,
        RedditTimeframe timeframe,
        int limit,
        bool unlimited,
        bool deepSweep,
        bool downloadImmediately) =>
        OnUiAsync(() => _vm.WebSubmitSubreddit(subreddit, searchQuery, sort, timeframe, limit, unlimited, deepSweep, downloadImmediately));

    public Task<WebActionResult> SubmitUserAsync(
        string username,
        RedditSort sort,
        RedditTimeframe timeframe,
        int limit,
        bool unlimited,
        bool deepSweep,
        bool downloadImmediately) =>
        OnUiAsync(() => _vm.WebSubmitUser(username, sort, timeframe, limit, unlimited, deepSweep, downloadImmediately));

    public Task<WebActionResult> StartDownloadSelectedAsync() =>
        OnUiAsync(() => _vm.WebStartDownloadSelected());

    public Task<WebActionResult> RetryFailedAsync() =>
        OnUiAsync(() => _vm.WebRetryFailed());

    public void TogglePauseResume() => _ = OnUiAsync(() =>
    {
        if (_vm.PauseResumeCommand.CanExecute(null))
            _vm.PauseResumeCommand.Execute(null);
    });

    public void CancelOperation() => _ = OnUiAsync(() =>
    {
        if (_vm.CancelCommand.CanExecute(null))
            _vm.CancelCommand.Execute(null);
    });

    public void ClearCompleted() => _ = OnUiAsync(() =>
    {
        if (_vm.ClearCompletedCommand.CanExecute(null))
            _vm.ClearCompletedCommand.Execute(null);
    });

    public void ClearFailed() => _ = OnUiAsync(() =>
    {
        if (_vm.ClearFailedCommand.CanExecute(null))
            _vm.ClearFailedCommand.Execute(null);
    });

    public void ClearQueue() => _ = OnUiAsync(() =>
    {
        if (_vm.ClearQueueCommand.CanExecute(null))
            _vm.ClearQueueCommand.Execute(null);
    });

    public void RemoveQueueItem(string uniqueKey) => _ = OnUiAsync(() =>
    {
        var match = _vm.Queue.FirstOrDefault(q => string.Equals(q.UniqueKey, uniqueKey, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            _vm.RemoveQueueItem(match);
    });

    public void SetQueueItemSelected(string uniqueKey, bool isSelected) => _ = OnUiAsync(() =>
    {
        var match = _vm.Queue.FirstOrDefault(q => string.Equals(q.UniqueKey, uniqueKey, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            match.IsSelected = isSelected;
    });

    public void SetAllQueueSelected(bool selected) => _ = OnUiAsync(() =>
    {
        var cmd = selected ? _vm.SelectAllCommand : _vm.SelectNoneCommand;
        if (cmd.CanExecute(null))
            cmd.Execute(null);
    });

    public IReadOnlyList<WatchlistEntry> GetWatchlist() => _vm.WatchlistStore.Load();

    public async Task SaveWatchlistAsync(IReadOnlyList<WatchlistEntry> entries)
    {
        await _vm.WatchlistStore.SaveAsync(entries);
        await OnUiAsync(() => _vm.RefreshWatchlistCount());
        OnVmWebEvent(new WebBridgeEvent("watchlist"));
    }

    public Task<WebActionResult> SyncWatchlistAsync(string? singleEntryId = null) =>
        OnUiAsync(() => _vm.WebSyncWatchlist(singleEntryId));

    public void ApplySettings(AppSettings updated) => _ = OnUiAsync(() => _vm.ApplyUpdatedSettings(updated));

    public Task<int> CleanEmptyFoldersAsync()
    {
        var root = GetSettings().OutputDirectory;
        return Task.Run(() => FileNameHelper.DeleteEmptySubfolders(root));
    }

    public async Task<int> PruneMissingHistoryAsync()
    {
        var removed = await Task.Run(() => _vm.HistoryStore.PruneMissingFiles());
        await OnUiAsync(() =>
        {
            if (_vm.ActiveWorkspaceTab == WorkspaceTab.Library)
                _ = _vm.RefreshOfflineLibraryAsync(force: true);
        });
        OnVmWebEvent(new WebBridgeEvent("library"));
        OnVmWebEvent(new WebBridgeEvent("status"));
        return removed;
    }

    public Task<WebActionResult> DeleteLibraryItemAsync(string uniqueKey) =>
        OnUiAsync(() => _vm.WebDeleteLibraryItem(uniqueKey));

    public void Dispose()
    {
        _vm.WebEventEmitted -= OnVmWebEvent;
    }
}
