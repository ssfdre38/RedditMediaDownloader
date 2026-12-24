using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RedditMediaDownloader.App.Infrastructure;
using RedditMediaDownloader.App.ViewModels;
using RedditMediaDownloader.App.Views;

namespace RedditMediaDownloader.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ClipboardWatcher _clipboardWatcher = new();
    private readonly SystemTrayService _trayService = new();
    private QuickPreviewWindow? _activePreviewWindow;

    public MainWindow()
    {
        InitializeComponent();

        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        // Restore saved window bounds (then clamp safely to current screen WorkArea)
        var s = _viewModel.Settings;
        if (s.SavedWindowWidth is > 600 && s.SavedWindowHeight is > 400)
        {
            Width = s.SavedWindowWidth.Value;
            Height = s.SavedWindowHeight.Value;
        }
        if (s.SavedWindowLeft is double left && s.SavedWindowTop is double top)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }

        WindowChromeHelper.EnableDarkTitleBar(this);
        if (s.SavedWindowMaximized)
            Loaded += (_, _) => WindowState = WindowState.Maximized;

        _clipboardWatcher.Attach(this);
        _clipboardWatcher.SupportedUrlsCopied += urls => _viewModel.HandleClipboardUrls(urls);
        _viewModel.ClipboardWatcherToggled += enabled => _clipboardWatcher.SetEnabled(enabled);

        _trayService.Attach(this);
        _trayService.RestoreRequested += RestoreFromTray;
        _viewModel.NotificationRequested += (title, body) => _trayService.ShowNotification(title, body);

        Closed += (_, _) =>
        {
            try { _activePreviewWindow?.Close(); } catch { }
            _activePreviewWindow = null;
            _clipboardWatcher.Dispose();
            _trayService.Dispose();
            _viewModel.Dispose();
        };
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        _viewModel.SaveWindowGeometry(bounds.Width, bounds.Height, bounds.Left, bounds.Top, WindowState == WindowState.Maximized);
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _viewModel.Settings.MinimizeToTray)
        {
            _trayService.EnsureTrayIconVisible("Reddit Media Downloader (click to restore)");
            Hide();
        }
    }

    private void RestoreFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Focus();
        });
    }

    private void WebUiBadge_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsWebUiRunning)
            _viewModel.OpenWebUiInBrowser();
        else
            OpenSettings_Click(sender, e);
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_viewModel.Settings, _viewModel.RedditClient, _viewModel.HistoryStore)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true && dialog.SavedSettings is not null)
            _viewModel.ApplyUpdatedSettings(dialog.SavedSettings);
    }

    private void OpenWatchlist_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new WatchlistWindow(_viewModel.WatchlistStore)
        {
            Owner = this
        };

        var result = dialog.ShowDialog();
        _viewModel.RefreshWatchlistCount();

        if (result == true && dialog.SyncRequested && !_viewModel.IsBusy)
            _ = _viewModel.SyncWatchlistAsync(isScheduled: false, singleEntryId: dialog.SingleSyncEntryId);
    }

    private void OpenQuickPreviewFor(IReadOnlyList<MediaItemViewModel> snapshot, MediaItemViewModel? item)
    {
        if (snapshot.Count == 0)
            return;

        var startIndex = item is null ? 0 : snapshot.ToList().IndexOf(item);
        if (startIndex < 0) startIndex = 0;

        if (_activePreviewWindow is { IsLoaded: true })
        {
            _activePreviewWindow.NavigateTo(snapshot, startIndex);
            return;
        }

        var options = new QuickPreviewOptions
        {
            Settings = _viewModel.Settings,
            ThumbnailLoader = _viewModel.ThumbnailLoader,
            OnItemDeleted = deleted => _viewModel.DeleteMediaFile(deleted),
            OnSaveGeometry = (w, h, l, t, max) => _viewModel.SaveViewerGeometry(w, h, l, t, max),
            OnSavePreferences = (vol, muted, sec, stripAll) => _viewModel.SaveViewerPreferences(vol, muted, sec, stripAll)
        };

        var preview = new QuickPreviewWindow(snapshot, startIndex, options);
        if (_viewModel.Settings.ViewerWindowLeft is null || _viewModel.Settings.ViewerWindowTop is null)
            preview.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        preview.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activePreviewWindow, preview))
                _activePreviewWindow = null;
        };

        _activePreviewWindow = preview;
        preview.Show();
        preview.Activate();
    }

    private void QuickPreviewRowButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MediaItemViewModel vm })
            OpenQuickPreviewFor(_viewModel.GetFilteredQueueSnapshot(), vm);
    }

    private void QuickPreviewMenu_Click(object sender, RoutedEventArgs e)
    {
        var selected = sender is MenuItem { DataContext: MediaItemViewModel vm } ? vm : QueueListBox.SelectedItem as MediaItemViewModel;
        OpenQuickPreviewFor(_viewModel.GetFilteredQueueSnapshot(), selected);
    }

    private void RemoveQueueItem_Click(object sender, RoutedEventArgs e)
    {
        var selected = sender is MenuItem { DataContext: MediaItemViewModel vm } ? vm : QueueListBox.SelectedItem as MediaItemViewModel;
        if (selected is not null)
            _viewModel.RemoveQueueItem(selected);
    }

    private void LibraryQuickPreviewBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MediaItemViewModel vm })
            OpenQuickPreviewFor(_viewModel.GetFilteredLibrarySnapshot(), vm);
    }

    private void LibraryQuickPreview_Click(object sender, RoutedEventArgs e)
    {
        var selected = sender is MenuItem { DataContext: MediaItemViewModel vm } ? vm : LibraryListBox.SelectedItem as MediaItemViewModel;
        OpenQuickPreviewFor(_viewModel.GetFilteredLibrarySnapshot(), selected);
    }

    private void DeleteLibraryFile_Click(object sender, RoutedEventArgs e)
    {
        var selected = sender is MenuItem { DataContext: MediaItemViewModel vm } ? vm : LibraryListBox.SelectedItem as MediaItemViewModel;
        if (selected is null) return;

        var usesRecycleBin = RecycleBinHelper.SupportsRecycleBin(selected.LocalFilePath);
        var confirm = MessageBox.Show(
            this,
            usesRecycleBin
                ? $"Move '{selected.FileName}' to the Windows Recycle Bin?"
                : $"Permanently delete '{selected.FileName}' from disk?",
            usesRecycleBin ? "Move to Recycle Bin" : "Delete Downloaded File",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm == MessageBoxResult.Yes)
            _viewModel.DeleteLibraryFile(selected);
    }

    private void OpenPrimaryActionFor(MediaItemViewModel vm, IReadOnlyList<MediaItemViewModel> snapshot)
    {
        if (_viewModel.Settings.OpenMediaInBuiltInViewer || !vm.CanOpenFile)
            OpenQuickPreviewFor(snapshot, vm);
        else
            vm.OpenFile();
    }

    private void QueueListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (QueueListBox.SelectedItem is MediaItemViewModel vm)
            OpenPrimaryActionFor(vm, _viewModel.GetFilteredQueueSnapshot());
    }

    private void QueueGridBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (QueueGridBox.SelectedItem is MediaItemViewModel vm)
            OpenPrimaryActionFor(vm, _viewModel.GetFilteredQueueSnapshot());
    }

    private void QueueListBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        HandleItemListKeyDown(QueueListBox.SelectedItem as MediaItemViewModel, _viewModel.GetFilteredQueueSnapshot(), e);

    private void QueueGridBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        HandleItemListKeyDown(QueueGridBox.SelectedItem as MediaItemViewModel, _viewModel.GetFilteredQueueSnapshot(), e);

    private void LibraryBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as ListBox)?.SelectedItem is MediaItemViewModel vm)
            OpenPrimaryActionFor(vm, _viewModel.GetFilteredLibrarySnapshot());
    }

    private void LibraryBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        HandleItemListKeyDown((sender as ListBox)?.SelectedItem as MediaItemViewModel, _viewModel.GetFilteredLibrarySnapshot(), e);

    private void HandleItemListKeyDown(MediaItemViewModel? vm, IReadOnlyList<MediaItemViewModel> snapshot, KeyEventArgs e)
    {
        if (vm is null) return;

        if (e.Key == Key.Space)
        {
            OpenQuickPreviewFor(snapshot, vm);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            OpenPrimaryActionFor(vm, snapshot);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && _viewModel.ActiveWorkspaceTab == Core.Models.WorkspaceTab.Queue)
        {
            _viewModel.RemoveQueueItem(vm);
            e.Handled = true;
        }
    }

    private void QueueRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MediaItemViewModel vm })
            _viewModel.RequestRowThumbnail(vm);
    }

    private void QueueRow_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is MediaItemViewModel vm)
            _viewModel.RequestRowThumbnail(vm);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.UnicodeText) && e.Data.GetData(DataFormats.UnicodeText) is string u)
            _viewModel.AddDroppedText(u);
        else if (e.Data.GetDataPresent(DataFormats.Text) && e.Data.GetData(DataFormats.Text) is string t)
            _viewModel.AddDroppedText(t);
    }
}
