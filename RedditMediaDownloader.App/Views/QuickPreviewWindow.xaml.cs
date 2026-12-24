using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RedditMediaDownloader.App.Infrastructure;
using RedditMediaDownloader.App.ViewModels;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.App.Views;

public partial class QuickPreviewWindow : Window
{
    private static readonly HttpClient PreviewHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly IReadOnlyList<MediaItemViewModel> _items;
    private readonly string _userAgent;
    private readonly DispatcherTimer _videoTimer;
    private readonly DispatcherTimer _gifTimer;
    private readonly DispatcherTimer _slideshowTimer;
    private readonly DispatcherTimer _toastTimer;

    private int _currentIndex;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _prefetchCts;
    private int _prefetchedIndex = -1;
    private BitmapImage? _prefetchedBitmap;
    private long? _prefetchedFileSize;

    // Video & Animated GIF state
    private bool _isVideoActive;
    private bool _isPlayingMedia;
    private bool _isDraggingSeek;
    private DecodedGif? _activeGif;
    private int _activeGifFrameIndex;

    // Zoom / Pan / Rotate state
    private double _zoom = 1.0;
    private double _rotationAngle;
    private bool _isPanning;
    private Point _panStartPoint;
    private double _panOriginX;
    private double _panOriginY;

    // Fullscreen & Slideshow state
    private bool _isFullscreen;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;
    private bool _isSlideshowActive;
    private int _slideshowSeconds = 5;

    public QuickPreviewWindow(IReadOnlyList<MediaItemViewModel> items, int startIndex, string userAgent)
    {
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);

        _items = items;
        _userAgent = userAgent;
        _currentIndex = Math.Clamp(startIndex, 0, Math.Max(0, items.Count - 1));

        _videoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _videoTimer.Tick += VideoTimer_Tick;

        _gifTimer = new DispatcherTimer();
        _gifTimer.Tick += GifTimer_Tick;

        _slideshowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_slideshowSeconds) };
        _slideshowTimer.Tick += SlideshowTimer_Tick;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBadge.Visibility = Visibility.Collapsed;
        };

        Closed += (_, _) =>
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _prefetchCts?.Cancel();
            _prefetchCts?.Dispose();
            _prefetchedBitmap = null;
            _slideshowTimer.Stop();
            _toastTimer.Stop();
            StopAllPlayback();
        };

        Loaded += (_, _) => _ = ShowCurrentAsync();
    }

    private MediaItemViewModel? Current =>
        _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex] : null;

    private async Task ShowCurrentAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        var wasVideo = _isVideoActive;
        StopAllPlayback();
        ResetViewportTransform(showToast: false);

        var vm = Current;
        if (vm is null)
            return;

        TitleText.Text = vm.Title;
        var dims = vm.Item.Width is > 0 && vm.Item.Height is > 0 ? $"  •  {vm.Item.Width}×{vm.Item.Height}" : string.Empty;
        var score = vm.Item.Score > 0 ? $"  •  ▲ {vm.Item.Score:N0}" : string.Empty;
        var flair = !string.IsNullOrWhiteSpace(vm.Item.Flair) ? $"  •  [{vm.Item.Flair}]" : string.Empty;
        SubtitleText.Text = $"{vm.KindBadge}  •  {vm.SubredditDisplay}  •  {vm.AuthorDisplay}{dims}{score}{flair}";
        CounterText.Text = $"{_currentIndex + 1} / {_items.Count}";
        PathText.Text = vm.CanOpenFile ? vm.LocalFilePath : vm.Item.MediaUrl;

        PrevBtn.IsEnabled = _currentIndex > 0;
        NextBtn.IsEnabled = _currentIndex < _items.Count - 1;
        OpenPhotosBtn.IsEnabled = vm.CanOpenFile;
        RevealBtn.IsEnabled = vm.CanOpenFile;

        if (wasVideo)
            PreviewImage.Source = null;
        ImageContainer.Visibility = Visibility.Visible;
        NoticeBanner.Visibility = Visibility.Collapsed;

        UpdateInfoHud(vm, null, null);
        BuildGalleryFilmstrip(vm);

        // 0. Instant hit if the next-slide prefetcher already decoded this slide!
        if (_prefetchedIndex == _currentIndex && _prefetchedBitmap is not null)
        {
            var preBmp = _prefetchedBitmap;
            var preSize = _prefetchedFileSize;
            _prefetchedIndex = -1;
            _prefetchedBitmap = null;
            _prefetchedFileSize = null;

            PreviewImage.Source = preBmp;
            UpdateInfoHud(vm, preBmp.PixelWidth, preBmp.PixelHeight, fileSizeBytes: preSize);
            RestartSlideshowTimerIfActive();
            StartPrefetchNextSlide();
            return;
        }

        // 1. Local file on disk (checked off the UI thread so NAS shares never stall arrow-key navigation!)
        if (vm.CanOpenFile && !string.IsNullOrWhiteSpace(vm.LocalFilePath))
        {
            var localPath = vm.LocalFilePath;
            var fileProbe = await Task.Run(() =>
            {
                try
                {
                    var fi = new FileInfo(localPath);
                    return fi.Exists ? (Exists: true, Size: (long?)fi.Length) : (Exists: false, Size: (long?)null);
                }
                catch
                {
                    return (Exists: false, Size: (long?)null);
                }
            }, ct);

            if (ct.IsCancellationRequested)
                return;

            if (fileProbe.Exists)
            {
                var ext = Path.GetExtension(localPath).ToLowerInvariant();
                if (ext is ".mp4" or ".webm" or ".mov")
                {
                    UpdateInfoHud(vm, null, null, fileSizeBytes: fileProbe.Size);
                    StartLocalVideo(localPath);
                    return;
                }

                if (ext == ".gif")
                {
                    var gifBytes = await Task.Run(() => ReadFileBytesShared(localPath), ct);
                    await LoadAndPlayGifBytesAsync(gifBytes, vm, ct, fileProbe.Size);
                    RestartSlideshowTimerIfActive();
                    StartPrefetchNextSlide();
                    return;
                }

                if (ext is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp")
                {
                    var bmp = await LoadLocalBitmapAsync(localPath);
                    if (!ct.IsCancellationRequested && bmp is not null)
                    {
                        PreviewImage.Source = bmp;
                        UpdateInfoHud(vm, bmp.PixelWidth, bmp.PixelHeight, fileSizeBytes: fileProbe.Size);
                        RestartSlideshowTimerIfActive();
                        StartPrefetchNextSlide();
                        return;
                    }
                }
            }
        }

        // 2. Remote preview fallback for not-yet-downloaded items
        var remoteUrl = vm.Kind is MediaKind.Image or MediaKind.GalleryImage or MediaKind.Gif
            ? vm.Item.MediaUrl
            : vm.Item.ThumbnailUrl;

        if (!string.IsNullOrWhiteSpace(remoteUrl) &&
            !remoteUrl.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            PreviewImage.Source = null;
            NoticeTitle.Text = "Loading preview...";
            NoticeSubtitle.Text = vm.Item.SourceHost;
            NoticeBanner.Visibility = Visibility.Visible;

            var bytes = await DownloadRemoteBytesAsync(remoteUrl, ct);
            if (!ct.IsCancellationRequested && bytes is { Length: > 0 })
            {
                if (remoteUrl.Contains(".gif", StringComparison.OrdinalIgnoreCase) || IsGifHeader(bytes))
                {
                    NoticeBanner.Visibility = Visibility.Collapsed;
                    await LoadAndPlayGifBytesAsync(bytes, vm, ct);
                    RestartSlideshowTimerIfActive();
                    StartPrefetchNextSlide();
                    return;
                }

                var bmp = await DecodeStaticBitmapAsync(bytes, ct);
                if (!ct.IsCancellationRequested && bmp is not null)
                {
                    NoticeBanner.Visibility = Visibility.Collapsed;
                    PreviewImage.Source = bmp;
                    UpdateInfoHud(vm, bmp.PixelWidth, bmp.PixelHeight);
                    RestartSlideshowTimerIfActive();
                    StartPrefetchNextSlide();
                    return;
                }
            }
        }

        if (!ct.IsCancellationRequested)
        {
            PreviewImage.Source = null;
            NoticeTitle.Text = vm.Kind == MediaKind.Video ? "Video Not Downloaded Yet" : "Preview Unavailable";
            NoticeSubtitle.Text = "Download the file to play inline, or click Post to view it in your browser.";
            NoticeBanner.Visibility = Visibility.Visible;
            RestartSlideshowTimerIfActive();
        }
    }

    private void StartPrefetchNextSlide()
    {
        var nextIdx = _currentIndex + 1;
        if (nextIdx >= _items.Count || nextIdx == _prefetchedIndex)
            return;

        var nextVm = _items[nextIdx];
        if (!nextVm.CanOpenFile || string.IsNullOrWhiteSpace(nextVm.LocalFilePath))
            return;

        var ext = Path.GetExtension(nextVm.LocalFilePath).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp"))
            return;

        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        _prefetchCts = new CancellationTokenSource();
        var ct = _prefetchCts.Token;
        var path = nextVm.LocalFilePath;

        _ = Task.Run(() =>
        {
            try
            {
                if (ct.IsCancellationRequested) return;
                var fi = new FileInfo(path);
                if (!fi.Exists) return;
                var bmp = DecodeStaticBitmapSync(ReadFileBytesShared(path));
                if (ct.IsCancellationRequested || bmp is null) return;
                var len = fi.Length;
                Dispatcher.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested && _currentIndex + 1 == nextIdx)
                    {
                        _prefetchedIndex = nextIdx;
                        _prefetchedBitmap = bmp;
                        _prefetchedFileSize = len;
                    }
                }, DispatcherPriority.Background);
            }
            catch { }
        }, ct);
    }

    private async Task LoadAndPlayGifBytesAsync(byte[] gifBytes, MediaItemViewModel vm, CancellationToken ct, long? fileSizeBytes = null)
    {
        var decoded = await GifAnimator.DecodeAsync(gifBytes, ct);
        if (ct.IsCancellationRequested)
            return;

        if (decoded is null || decoded.Frames.Count == 0)
        {
            var fallback = await DecodeStaticBitmapAsync(gifBytes, ct);
            if (!ct.IsCancellationRequested && fallback is not null)
            {
                PreviewImage.Source = fallback;
                UpdateInfoHud(vm, fallback.PixelWidth, fallback.PixelHeight, fileSizeBytes: fileSizeBytes);
            }
            return;
        }

        UpdateInfoHud(vm, decoded.Width, decoded.Height, decoded.Frames.Count, fileSizeBytes);

        if (decoded.Frames.Count == 1)
        {
            PreviewImage.Source = decoded.Frames[0].Image;
            return;
        }

        _activeGif = decoded;
        _activeGifFrameIndex = 0;
        _isPlayingMedia = true;
        _isVideoActive = false;

        PreviewImage.Source = decoded.Frames[0].Image;

        // Show transport controls for animated GIFs (frame scrubber + play/pause)
        MediaControlsBar.Visibility = Visibility.Visible;
        MuteBtn.Visibility = Visibility.Collapsed;
        PlayPauseBtn.Content = "Pause";
        SeekSlider.Maximum = Math.Max(1, decoded.Frames.Count - 1);
        SeekSlider.Value = 0;
        TimecodeText.Text = $"Frame 1 / {decoded.Frames.Count}";

        _gifTimer.Interval = decoded.Frames[0].Delay;
        _gifTimer.Start();
    }

    private void GifTimer_Tick(object? sender, EventArgs e)
    {
        if (_activeGif is null || !_isPlayingMedia)
            return;

        var next = _activeGifFrameIndex + 1;
        if (next >= _activeGif.Frames.Count)
        {
            if (LoopCheckBox.IsChecked == true)
            {
                next = 0;
            }
            else
            {
                _gifTimer.Stop();
                _isPlayingMedia = false;
                PlayPauseBtn.Content = "Play";
                return;
            }
        }

        _activeGifFrameIndex = next;
        var frame = _activeGif.Frames[next];
        PreviewImage.Source = frame.Image;
        _gifTimer.Interval = frame.Delay;

        if (!_isDraggingSeek)
        {
            SeekSlider.Value = next;
            TimecodeText.Text = $"Frame {next + 1} / {_activeGif.Frames.Count}";
        }
    }

    private void StartLocalVideo(string filePath)
    {
        try
        {
            _slideshowTimer.Stop(); // Wait for video end if slideshow is running
            ImageContainer.Visibility = Visibility.Collapsed;
            VideoPlayer.Visibility = Visibility.Visible;
            MediaControlsBar.Visibility = Visibility.Visible;
            MuteBtn.Visibility = Visibility.Visible;

            _isVideoActive = true;
            _isPlayingMedia = true;
            VideoPlayer.Source = new Uri(Path.GetFullPath(filePath));
            VideoPlayer.Play();
            PlayPauseBtn.Content = "Pause";
            _videoTimer.Start();
        }
        catch (Exception ex)
        {
            StopAllPlayback();
            NoticeTitle.Text = "Inline Video Playback Unavailable";
            NoticeSubtitle.Text = $"{ex.Message} — Press Enter to open in default player.";
            NoticeBanner.Visibility = Visibility.Visible;
        }
    }

    private void StopAllPlayback()
    {
        _videoTimer.Stop();
        _gifTimer.Stop();
        _activeGif = null;
        _activeGifFrameIndex = 0;
        _isVideoActive = false;
        _isPlayingMedia = false;

        try
        {
            VideoPlayer.Stop();
            VideoPlayer.Close();
            VideoPlayer.Source = null;
        }
        catch { }

        VideoPlayer.Visibility = Visibility.Collapsed;
        MediaControlsBar.Visibility = Visibility.Collapsed;
        SeekSlider.Value = 0;
        TimecodeText.Text = "00:00 / 00:00";
    }

    // --- Zoom / Pan / Rotate ---

    private void Stage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isVideoActive || PreviewImage.Source is null)
            return;

        var factor = e.Delta > 0 ? 1.18 : 1.0 / 1.18;
        ApplyZoom(_zoom * factor, e.GetPosition(StageGrid));
        e.Handled = true;
    }

    private void Stage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isVideoActive || PreviewImage.Source is null)
            return;

        if (e.ClickCount == 2)
        {
            if (Math.Abs(_zoom - 1.0) > 0.05)
                ResetViewportTransform(showToast: true);
            else
                ApplyZoom(2.2, e.GetPosition(StageGrid));
            e.Handled = true;
            return;
        }

        if (_zoom > 1.01)
        {
            _isPanning = true;
            _panStartPoint = e.GetPosition(StageGrid);
            _panOriginX = ImageTranslate.X;
            _panOriginY = ImageTranslate.Y;
            StageGrid.CaptureMouse();
            StageGrid.Cursor = Cursors.SizeAll;
            e.Handled = true;
        }
    }

    private void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning)
            return;

        var current = e.GetPosition(StageGrid);
        ImageTranslate.X = _panOriginX + (current.X - _panStartPoint.X);
        ImageTranslate.Y = _panOriginY + (current.Y - _panStartPoint.Y);
    }

    private void Stage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning)
            return;

        _isPanning = false;
        StageGrid.ReleaseMouseCapture();
        StageGrid.Cursor = _zoom > 1.01 ? Cursors.Hand : Cursors.Arrow;
    }

    private void ApplyZoom(double newZoom, Point? anchor = null)
    {
        newZoom = Math.Clamp(newZoom, 0.25, 12.0);
        if (Math.Abs(newZoom - 1.0) < 0.04)
            newZoom = 1.0;

        if (anchor is Point p && StageGrid.ActualWidth > 0 && StageGrid.ActualHeight > 0 && _zoom > 0)
        {
            var centerX = StageGrid.ActualWidth / 2.0;
            var centerY = StageGrid.ActualHeight / 2.0;
            var dx = p.X - centerX - ImageTranslate.X;
            var dy = p.Y - centerY - ImageTranslate.Y;
            var ratio = newZoom / _zoom;
            ImageTranslate.X -= dx * (ratio - 1.0);
            ImageTranslate.Y -= dy * (ratio - 1.0);
        }

        _zoom = newZoom;
        ImageScale.ScaleX = _zoom;
        ImageScale.ScaleY = _zoom;

        if (Math.Abs(_zoom - 1.0) < 0.01)
        {
            ImageTranslate.X = 0;
            ImageTranslate.Y = 0;
            ZoomResetBtn.Content = "Fit";
            StageGrid.Cursor = Cursors.Arrow;
        }
        else
        {
            ZoomResetBtn.Content = $"{Math.Round(_zoom * 100)}%";
            StageGrid.Cursor = Cursors.Hand;
        }
    }

    private void ResetViewportTransform(bool showToast)
    {
        _zoom = 1.0;
        _rotationAngle = 0;
        ImageScale.ScaleX = 1.0;
        ImageScale.ScaleY = 1.0;
        ImageRotate.Angle = 0;
        ImageTranslate.X = 0;
        ImageTranslate.Y = 0;
        ZoomResetBtn.Content = "Fit";
        StageGrid.Cursor = Cursors.Arrow;
        if (showToast) ShowToast("Reset to Fit");
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ApplyZoom(_zoom * 1.25);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ApplyZoom(_zoom / 1.25);
    private void ZoomReset_Click(object sender, RoutedEventArgs e) => ResetViewportTransform(showToast: true);

    private void RotateLeft_Click(object sender, RoutedEventArgs e)
    {
        _rotationAngle = (_rotationAngle - 90 + 360) % 360;
        ImageRotate.Angle = _rotationAngle;
        ShowToast($"Rotated {_rotationAngle:0}°");
    }

    private void RotateRight_Click(object sender, RoutedEventArgs e)
    {
        _rotationAngle = (_rotationAngle + 90) % 360;
        ImageRotate.Angle = _rotationAngle;
        ShowToast($"Rotated {_rotationAngle:0}°");
    }

    // --- Fullscreen, Slideshow, Copy, Info HUD ---

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _savedWindowStyle = WindowStyle;
            _savedWindowState = WindowState;
            _savedResizeMode = ResizeMode;

            HeaderBar.Visibility = Visibility.Collapsed;
            FooterBar.Visibility = Visibility.Collapsed;
            ExitFullscreenFloatingBtn.Visibility = Visibility.Visible;

            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
            FullscreenBtn.Content = "Exit Fullscreen";
        }
        else
        {
            WindowStyle = _savedWindowStyle;
            ResizeMode = _savedResizeMode;
            WindowState = _savedWindowState;

            HeaderBar.Visibility = Visibility.Visible;
            FooterBar.Visibility = Visibility.Visible;
            ExitFullscreenFloatingBtn.Visibility = Visibility.Collapsed;
            _isFullscreen = false;
            FullscreenBtn.Content = "Fullscreen";
        }
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleSlideshow()
    {
        _isSlideshowActive = !_isSlideshowActive;
        SlideshowBtn.Content = _isSlideshowActive ? "Stop Show" : "Slideshow";

        if (_isSlideshowActive)
        {
            ShowToast($"Slideshow ON ({_slideshowSeconds}s)");
            if (!_isVideoActive)
            {
                _slideshowTimer.Interval = TimeSpan.FromSeconds(_slideshowSeconds);
                _slideshowTimer.Start();
            }
        }
        else
        {
            _slideshowTimer.Stop();
            ShowToast("Slideshow OFF");
        }
    }

    private void RestartSlideshowTimerIfActive()
    {
        _slideshowTimer.Stop();
        if (_isSlideshowActive && !_isVideoActive)
        {
            _slideshowTimer.Interval = TimeSpan.FromSeconds(_slideshowSeconds);
            _slideshowTimer.Start();
        }
    }

    private void SlideshowTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isSlideshowActive || _items.Count <= 1)
            return;

        _currentIndex = (_currentIndex + 1) % _items.Count;
        _ = ShowCurrentAsync();
    }

    private void Slideshow_Click(object sender, RoutedEventArgs e) => ToggleSlideshow();

    private void SlideshowInterval_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SlideshowIntervalCombo?.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out var sec))
        {
            _slideshowSeconds = Math.Clamp(sec, 2, 60);
            if (_slideshowTimer is not null && _isSlideshowActive)
            {
                _slideshowTimer.Interval = TimeSpan.FromSeconds(_slideshowSeconds);
                ShowToast($"Slideshow interval: {_slideshowSeconds}s");
            }
        }
    }

    private void CopyCurrentImageToClipboard()
    {
        try
        {
            if (PreviewImage.Source is BitmapSource bmp)
            {
                Clipboard.SetImage(bmp);
                ShowToast("Image copied to clipboard");
            }
            else if (Current?.CanOpenFile == true && !string.IsNullOrWhiteSpace(Current.LocalFilePath))
            {
                var files = new System.Collections.Specialized.StringCollection { Current.LocalFilePath };
                Clipboard.SetFileDropList(files);
                ShowToast("Media file copied to clipboard");
            }
        }
        catch
        {
            ShowToast("Clipboard busy — try again");
        }
    }

    private void CopyImage_Click(object sender, RoutedEventArgs e) => CopyCurrentImageToClipboard();

    private void ToggleInfoHud()
    {
        InfoHudPanel.Visibility = InfoHudPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void InfoHud_Click(object sender, RoutedEventArgs e) => ToggleInfoHud();

    private void UpdateInfoHud(MediaItemViewModel vm, int? pixelW, int? pixelH, int? gifFrames = null, long? fileSizeBytes = null)
    {
        var lines = new List<string>
        {
            $"Title: {vm.Title}",
            $"Subreddit: {vm.SubredditDisplay}   |   Author: {vm.AuthorDisplay}",
            $"Type: {vm.KindBadge} ({vm.Item.FileExtension.TrimStart('.').ToUpperInvariant()})"
        };

        var w = pixelW ?? vm.Item.Width;
        var h = pixelH ?? vm.Item.Height;
        if (w is > 0 && h is > 0)
            lines.Add($"Resolution: {w} × {h} px");

        if (gifFrames is > 1)
            lines.Add($"Animation: {gifFrames} frames");

        if (vm.Item.Score > 0)
            lines.Add($"Score: ▲ {vm.Item.Score:N0}");

        if (!string.IsNullOrWhiteSpace(vm.Item.Flair))
            lines.Add($"Flair: {vm.Item.Flair}");

        if (vm.Item.CreatedUtc > DateTimeOffset.UnixEpoch)
            lines.Add($"Posted: {vm.Item.CreatedUtc.ToLocalTime():g}");

        if (vm.CanOpenFile && !string.IsNullOrWhiteSpace(vm.LocalFilePath))
        {
            if (fileSizeBytes is > 0)
                lines.Add($"File Size: {FileNameHelper.FormatBytes(fileSizeBytes.Value)}");
            lines.Add($"Saved: {vm.LocalFilePath}");
        }
        else
        {
            lines.Add($"Source: {vm.Item.SourceHost}");
        }

        HudDetailsText.Text = string.Join(Environment.NewLine, lines);
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBadge.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // --- Gallery Filmstrip & Transport Controls ---

    private void BuildGalleryFilmstrip(MediaItemViewModel active)
    {
        FilmstripPanel.Children.Clear();
        if (string.IsNullOrWhiteSpace(active.Item.PostId))
        {
            FilmstripBar.Visibility = Visibility.Collapsed;
            return;
        }

        var siblings = new List<(int Index, MediaItemViewModel Vm)>();
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Item.PostId, active.Item.PostId, StringComparison.OrdinalIgnoreCase))
                siblings.Add((i, _items[i]));
        }

        if (siblings.Count <= 1)
        {
            FilmstripBar.Visibility = Visibility.Collapsed;
            return;
        }

        FilmstripBar.Visibility = Visibility.Visible;
        var accent = (Brush)FindResource("AccentPrimaryBrush");
        var subtle = (Brush)FindResource("BorderSubtleBrush");

        foreach (var (idx, sib) in siblings)
        {
            var isCurrent = idx == _currentIndex;
            var border = new Border
            {
                Width = 54,
                Height = 44,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 0, 6, 0),
                BorderBrush = isCurrent ? accent : subtle,
                BorderThickness = new Thickness(isCurrent ? 2 : 1),
                Background = (Brush)FindResource("BgSurfaceBrush"),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                ToolTip = $"Slide {sib.Item.GalleryIndex}/{sib.Item.GalleryTotal}"
            };

            border.Child = sib.Thumbnail is not null
                ? new Image { Source = sib.Thumbnail, Stretch = Stretch.UniformToFill }
                : new TextBlock
                {
                    Text = $"{sib.Item.GalleryIndex}",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("TextSecondaryBrush")
                };

            var targetIdx = idx;
            border.MouseLeftButtonUp += (_, _) =>
            {
                _currentIndex = targetIdx;
                _ = ShowCurrentAsync();
            };

            FilmstripPanel.Children.Add(border);
        }
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            var total = VideoPlayer.NaturalDuration.TimeSpan;
            SeekSlider.Maximum = Math.Max(1, total.TotalSeconds);
            TimecodeText.Text = $"00:00 / {FormatTime(total)}";
        }
    }

    private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_isSlideshowActive && _items.Count > 1)
        {
            _currentIndex = (_currentIndex + 1) % _items.Count;
            _ = ShowCurrentAsync();
            return;
        }

        if (LoopCheckBox.IsChecked == true)
        {
            VideoPlayer.Position = TimeSpan.Zero;
            VideoPlayer.Play();
            _isPlayingMedia = true;
            PlayPauseBtn.Content = "Pause";
        }
        else
        {
            _isPlayingMedia = false;
            PlayPauseBtn.Content = "Play";
        }
    }

    private void VideoPlayer_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        StopAllPlayback();
        ImageContainer.Visibility = Visibility.Visible;
        if (Current?.Thumbnail is not null)
            PreviewImage.Source = Current.Thumbnail;
        NoticeTitle.Text = "Codec Not Supported Inline";
        NoticeSubtitle.Text = "Press Enter to open in your default video player.";
        NoticeBanner.Visibility = Visibility.Visible;
    }

    private void VideoTimer_Tick(object? sender, EventArgs e)
    {
        if (_isDraggingSeek || !VideoPlayer.NaturalDuration.HasTimeSpan)
            return;

        var pos = VideoPlayer.Position;
        var dur = VideoPlayer.NaturalDuration.TimeSpan;
        SeekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, SeekSlider.Maximum);
        TimecodeText.Text = $"{FormatTime(pos)} / {FormatTime(dur)}";
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void TogglePlayPause()
    {
        if (_isVideoActive)
        {
            if (_isPlayingMedia)
            {
                VideoPlayer.Pause();
                _isPlayingMedia = false;
                PlayPauseBtn.Content = "Play";
            }
            else
            {
                VideoPlayer.Play();
                _isPlayingMedia = true;
                PlayPauseBtn.Content = "Pause";
            }
        }
        else if (_activeGif is not null)
        {
            if (_isPlayingMedia)
            {
                _gifTimer.Stop();
                _isPlayingMedia = false;
                PlayPauseBtn.Content = "Play";
            }
            else
            {
                _isPlayingMedia = true;
                PlayPauseBtn.Content = "Pause";
                _gifTimer.Start();
            }
        }
    }

    private void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();

    private void ToggleMute()
    {
        if (!_isVideoActive) return;
        VideoPlayer.IsMuted = !VideoPlayer.IsMuted;
        MuteBtn.Content = VideoPlayer.IsMuted ? "Unmute" : "Mute";
        ShowToast(VideoPlayer.IsMuted ? "Muted" : "Unmuted");
    }

    private void SeekSlider_DragStart(object sender, MouseButtonEventArgs e) => _isDraggingSeek = true;

    private void SeekSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSeek = false;
        ApplySeekPosition(SeekSlider.Value);
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isDraggingSeek)
            ApplySeekPosition(e.NewValue);
    }

    private void ApplySeekPosition(double value)
    {
        if (_isVideoActive && VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            var target = TimeSpan.FromSeconds(value);
            VideoPlayer.Position = target;
            TimecodeText.Text = $"{FormatTime(target)} / {FormatTime(VideoPlayer.NaturalDuration.TimeSpan)}";
        }
        else if (_activeGif is not null)
        {
            var idx = Math.Clamp((int)Math.Round(value), 0, _activeGif.Frames.Count - 1);
            _activeGifFrameIndex = idx;
            PreviewImage.Source = _activeGif.Frames[idx].Image;
            TimecodeText.Text = $"Frame {idx + 1} / {_activeGif.Frames.Count}";
        }
    }

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");

    private static bool IsGifHeader(byte[] bytes) =>
        bytes.Length >= 6 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F';

    private static byte[] ReadFileBytesShared(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static Task<BitmapImage?> LoadLocalBitmapAsync(string filePath) => Task.Run(() =>
    {
        try
        {
            return DecodeStaticBitmapSync(ReadFileBytesShared(filePath));
        }
        catch { return null; }
    });

    private static Task<BitmapImage?> DecodeStaticBitmapAsync(byte[] bytes, CancellationToken ct) =>
        Task.Run(() => DecodeStaticBitmapSync(bytes), ct);

    private static BitmapImage? DecodeStaticBitmapSync(byte[] bytes)
    {
        try
        {
            var bmp = new BitmapImage();
            using var ms = new MemoryStream(bytes);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private async Task<byte[]?> DownloadRemoteBytesAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(_userAgent) ? "windows:RedditMediaDownloader:v3.0.0" : _userAgent);
            using var resp = await PreviewHttp.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            return bytes.Length is > 0 and <= 30 * 1024 * 1024 ? bytes : null;
        }
        catch { return null; }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            CopyCurrentImageToClipboard();
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                if (_isFullscreen) ToggleFullscreen();
                else Close();
                e.Handled = true;
                break;
            case Key.Space:
                Close();
                e.Handled = true;
                break;
            case Key.F or Key.F11:
                ToggleFullscreen();
                e.Handled = true;
                break;
            case Key.S:
                ToggleSlideshow();
                e.Handled = true;
                break;
            case Key.I:
                ToggleInfoHud();
                e.Handled = true;
                break;
            case Key.K:
                TogglePlayPause();
                e.Handled = true;
                break;
            case Key.M:
                ToggleMute();
                e.Handled = true;
                break;
            case Key.OemPlus or Key.Add:
                ApplyZoom(_zoom * 1.25);
                e.Handled = true;
                break;
            case Key.OemMinus or Key.Subtract:
                ApplyZoom(_zoom / 1.25);
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0 or Key.R:
                ResetViewportTransform(showToast: true);
                e.Handled = true;
                break;
            case Key.OemOpenBrackets:
                RotateLeft_Click(sender, e);
                e.Handled = true;
                break;
            case Key.OemCloseBrackets:
                RotateRight_Click(sender, e);
                e.Handled = true;
                break;
            case Key.Left when _currentIndex > 0:
                _currentIndex--;
                _ = ShowCurrentAsync();
                e.Handled = true;
                break;
            case Key.Right when _currentIndex < _items.Count - 1:
                _currentIndex++;
                _ = ShowCurrentAsync();
                e.Handled = true;
                break;
            case Key.Enter:
                Current?.OpenFile();
                e.Handled = true;
                break;
        }
    }

    private void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (_currentIndex > 0)
        {
            _currentIndex--;
            _ = ShowCurrentAsync();
        }
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_currentIndex < _items.Count - 1)
        {
            _currentIndex++;
            _ = ShowCurrentAsync();
        }
    }

    private void OpenPhotos_Click(object sender, RoutedEventArgs e) => Current?.OpenFile();
    private void Reveal_Click(object sender, RoutedEventArgs e) => Current?.RevealInExplorer();
    private void OpenPost_Click(object sender, RoutedEventArgs e) => Current?.OpenPostInBrowser();
}
