using System.ComponentModel;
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

public sealed class QuickPreviewOptions
{
    public required AppSettings Settings { get; init; }
    public ThumbnailLoader? ThumbnailLoader { get; init; }
    public Action<MediaItemViewModel>? OnItemDeleted { get; init; }
    public Action<double, double, double, double, bool>? OnSaveGeometry { get; init; }
    public Action<double, bool, int, bool>? OnSavePreferences { get; init; }
}

public partial class QuickPreviewWindow : Window
{
    private static readonly HttpClient PreviewHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    private sealed record CachedSlide(BitmapSource Image, ushort ExifOrientation, long? FileSizeBytes);

    private readonly QuickPreviewOptions _options;
    private readonly string _userAgent;
    private List<MediaItemViewModel> _items;
    private int _currentIndex;

    private readonly DispatcherTimer _videoTimer;
    private readonly DispatcherTimer _gifTimer;
    private readonly DispatcherTimer _slideshowTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _idleTimer;

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _prefetchCts;
    private CancellationTokenSource? _filmstripThumbCts;

    // Bidirectional sliding decoded cache (keeps [-2..+3] around _currentIndex for 0ms NAS navigation)
    private readonly Dictionary<int, CachedSlide> _slideCache = [];

    // Video & Animated GIF state
    private bool _isVideoActive;
    private bool _isPlayingMedia;
    private bool _isDraggingSeek;
    private DecodedGif? _activeGif;
    private int _activeGifFrameIndex;
    private double _playbackSpeed = 1.0;
    private double _volume = 0.85;
    private bool _isMuted;
    private bool _suppressVolumeEvent;

    // Viewport state (exact physical pixel scale pipeline: Flip -> Rotate -> Scale -> Translate)
    private double _imagePixelW;
    private double _imagePixelH;
    private bool _isShowingPlaceholder;
    private ushort _currentExifOrientation = 1;
    private long? _currentFileSizeBytes;
    private ViewerFitMode _fitMode = ViewerFitMode.FitScreen;
    private bool _isCustomZoom;
    private double _scale = 1.0;
    private int _rotationAngle;
    private bool _flipH;
    private bool _flipV;
    private double _panX;
    private double _panY;

    // Pan & Minimap drag state
    private bool _isPanning;
    private Point _panStartPoint;
    private double _panOriginX;
    private double _panOriginY;
    private bool _isDraggingMinimap;
    private ImageSource? _minimapSource;
    private int _minimapRotation = -1;
    private bool _minimapFlipH;
    private bool _minimapFlipV;

    // Fullscreen, Slideshow & Filmstrip state
    private bool _isFullscreen;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;
    private Rect _savedNormalBounds;
    private bool _isSlideshowActive;
    private int _slideshowSeconds = 5;
    private bool _showFilmstripForAll;
    private string _activeFilmstripKey = string.Empty;
    private readonly Dictionary<int, Border> _filmstripBorders = [];
    private int _highlightedFilmstripIndex = -1;
    private bool _isInitialized;

    public QuickPreviewWindow(IReadOnlyList<MediaItemViewModel> items, int startIndex, QuickPreviewOptions options)
    {
        InitializeComponent();

        _options = options;
        _userAgent = options.Settings.UserAgent;
        _items = [.. items];
        _currentIndex = Math.Clamp(startIndex, 0, Math.Max(0, _items.Count - 1));

        // Restore saved window geometry & viewer preferences
        var s = options.Settings;
        if (s.ViewerWindowWidth is > 600 && s.ViewerWindowHeight is > 420)
        {
            Width = s.ViewerWindowWidth.Value;
            Height = s.ViewerWindowHeight.Value;
        }
        if (s.ViewerWindowLeft is double left && s.ViewerWindowTop is double top)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }

        WindowChromeHelper.EnableDarkTitleBar(this, clampToPrimaryWorkArea: false);

        _volume = Math.Clamp(s.ViewerVolume, 0.0, 1.0);
        _isMuted = s.ViewerMuted;
        _slideshowSeconds = Math.Clamp(s.ViewerSlideshowSeconds, 2, 60);
        _showFilmstripForAll = s.ViewerShowFilmstripForAll;

        _suppressVolumeEvent = true;
        VolumeSlider.Value = _volume;
        _suppressVolumeEvent = false;
        VideoPlayer.Volume = _volume;
        VideoPlayer.IsMuted = _isMuted;
        MuteBtn.Content = _isMuted ? "🔇" : "🔊";

        SelectComboByTag(SlideshowIntervalCombo, _slideshowSeconds.ToString());
        UpdateFilmstripToggleVisual();

        _videoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _videoTimer.Tick += VideoTimer_Tick;

        _gifTimer = new DispatcherTimer();
        _gifTimer.Tick += GifTimer_Tick;

        _slideshowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_slideshowSeconds) };
        _slideshowTimer.Tick += SlideshowTimer_Tick;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBadge.Visibility = Visibility.Collapsed;
        };

        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _idleTimer.Tick += IdleTimer_Tick;

        Closed += (_, _) =>
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _prefetchCts?.Cancel();
            _prefetchCts?.Dispose();
            _filmstripThumbCts?.Cancel();
            _filmstripThumbCts?.Dispose();
            _slideCache.Clear();
            _slideshowTimer.Stop();
            _toastTimer.Stop();
            _idleTimer.Stop();
            StopAllPlayback();
        };

        Loaded += (_, _) =>
        {
            _isInitialized = true;
            if (s.ViewerWindowMaximized && !_isFullscreen)
                WindowState = WindowState.Maximized;
            _ = ShowCurrentAsync();
        };
    }

    /// <summary>
    /// Reuses an already-open viewer window when the user selects another item in the main window.
    /// </summary>
    public void NavigateTo(IReadOnlyList<MediaItemViewModel> items, int startIndex)
    {
        if (items.Count == 0)
            return;

        _items = [.. items];
        _currentIndex = Math.Clamp(startIndex, 0, _items.Count - 1);
        _slideCache.Clear();
        _activeFilmstripKey = string.Empty;
        _filmstripBorders.Clear();
        _highlightedFilmstripIndex = -1;

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
        Focus();
        _ = ShowCurrentAsync();
    }

    private MediaItemViewModel? Current =>
        _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex] : null;

    private (double DpiX, double DpiY) GetDpiScales()
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0, dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0);
        }
        catch
        {
            return (1.0, 1.0);
        }
    }

    private (double BaseW, double BaseH) GetBaseImageDipSize()
    {
        if (_imagePixelW <= 0 || _imagePixelH <= 0)
            return (0, 0);

        var (dx, dy) = GetDpiScales();
        return (_imagePixelW / dx, _imagePixelH / dy);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        Rect bounds;
        bool maximized;

        if (_isFullscreen)
        {
            bounds = _savedNormalBounds.Width > 100 && _savedNormalBounds.Height > 100
                ? _savedNormalBounds
                : RestoreBounds;
            maximized = _savedWindowState == WindowState.Maximized;
        }
        else
        {
            bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            maximized = WindowState == WindowState.Maximized;
        }

        if (bounds.Width > 400 && bounds.Height > 300)
            _options.OnSaveGeometry?.Invoke(bounds.Width, bounds.Height, bounds.Left, bounds.Top, maximized);

        _options.OnSavePreferences?.Invoke(_volume, _isMuted, _slideshowSeconds, _showFilmstripForAll);
    }

    // --- Media Loading & Bidirectional Prefetch Cache ---

    private async Task ShowCurrentAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        StopAllPlayback();
        ResetTransformState(ViewerFitMode.FitScreen);
        _currentExifOrientation = 1;
        _currentFileSizeBytes = null;
        _isShowingPlaceholder = false;
        LoadingPill.Visibility = Visibility.Collapsed;
        NoticeBanner.Visibility = Visibility.Collapsed;
        MinimapCard.Visibility = Visibility.Collapsed;

        var vm = Current;
        if (vm is null)
            return;

        UpdateHeaderMetadata(vm, null, null, null);
        CounterText.Text = $"{_currentIndex + 1} / {_items.Count}";
        PathText.Text = vm.CanOpenFile ? vm.LocalFilePath : vm.Item.MediaUrl;

        PrevBtn.IsEnabled = _currentIndex > 0;
        NextBtn.IsEnabled = _currentIndex < _items.Count - 1;
        OpenPhotosBtn.IsEnabled = vm.CanOpenFile;
        RevealBtn.IsEnabled = vm.CanOpenFile;
        DeleteBtn.IsEnabled = vm.CanOpenFile;
        CtxOpenPhotosItem.IsEnabled = vm.CanOpenFile;
        CtxRevealItem.IsEnabled = vm.CanOpenFile;
        CtxDeleteItem.IsEnabled = vm.CanOpenFile;

        StageCanvas.Visibility = Visibility.Visible;
        UpdateInfoHud(vm, null, null);
        UpdateFilmstrip(vm);
        EvictDistantCacheEntries();

        // 0. Instant 0ms hit from sliding bidirectional cache!
        if (_slideCache.TryGetValue(_currentIndex, out var cached))
        {
            _currentExifOrientation = cached.ExifOrientation;
            _currentFileSizeBytes = cached.FileSizeBytes;
            SetPreviewBitmap(cached.Image, isPlaceholder: false);
            UpdateHeaderMetadata(vm, cached.Image.PixelWidth, cached.Image.PixelHeight, cached.FileSizeBytes);
            UpdateInfoHud(vm, cached.Image.PixelWidth, cached.Image.PixelHeight, fileSizeBytes: cached.FileSizeBytes);
            RestartSlideshowTimerIfActive();
            StartPrefetchWindow();
            return;
        }

        // 1. Local file on disk (probed off-UI thread so NAS shares never stall arrow keys)
        if (vm.CanOpenFile && !string.IsNullOrWhiteSpace(vm.LocalFilePath))
        {
            var localPath = vm.LocalFilePath;
            var ext = Path.GetExtension(localPath).ToLowerInvariant();

            // Show cached thumbnail immediately while reading full-res from disk/NAS
            if (ViewerViewportMath.IsSupportedLocalImageExtension(ext) || ext == ".gif")
                ShowThumbnailPlaceholderIfAvailable(vm, "Loading full resolution...");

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
                _currentFileSizeBytes = fileProbe.Size;

                if (ViewerViewportMath.IsSupportedLocalVideoExtension(ext))
                {
                    LoadingPill.Visibility = Visibility.Collapsed;
                    UpdateHeaderMetadata(vm, null, null, fileProbe.Size);
                    UpdateInfoHud(vm, null, null, fileSizeBytes: fileProbe.Size);
                    StartLocalVideo(localPath);
                    StartPrefetchWindow();
                    return;
                }

                if (ext == ".gif")
                {
                    var gifBytes = await Task.Run(() => ReadFileBytesShared(localPath), ct);
                    if (ct.IsCancellationRequested) return;
                    LoadingPill.Visibility = Visibility.Collapsed;
                    await LoadAndPlayGifBytesAsync(gifBytes, vm, ct, fileProbe.Size);
                    RestartSlideshowTimerIfActive();
                    StartPrefetchWindow();
                    return;
                }

                if (ViewerViewportMath.IsSupportedLocalImageExtension(ext))
                {
                    var decoded = await Task.Run(() =>
                    {
                        try { return ExifImageDecoder.Decode(ReadFileBytesShared(localPath)); }
                        catch { return null; }
                    }, ct);

                    if (ct.IsCancellationRequested)
                        return;

                    LoadingPill.Visibility = Visibility.Collapsed;
                    if (decoded is not null)
                    {
                        _currentExifOrientation = decoded.ExifOrientation;
                        _slideCache[_currentIndex] = new CachedSlide(decoded.Image, decoded.ExifOrientation, fileProbe.Size);
                        SetPreviewBitmap(decoded.Image, isPlaceholder: false);
                        UpdateHeaderMetadata(vm, decoded.Image.PixelWidth, decoded.Image.PixelHeight, fileProbe.Size);
                        UpdateInfoHud(vm, decoded.Image.PixelWidth, decoded.Image.PixelHeight, fileSizeBytes: fileProbe.Size);
                        RestartSlideshowTimerIfActive();
                        StartPrefetchWindow();
                        return;
                    }
                }
            }
        }

        // 2. Remote preview fallback for un-downloaded items
        var remoteUrl = vm.Kind is MediaKind.Image or MediaKind.GalleryImage or MediaKind.Gif
            ? vm.Item.MediaUrl
            : vm.Item.ThumbnailUrl;

        if (!string.IsNullOrWhiteSpace(remoteUrl) &&
            !remoteUrl.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            if (vm.Thumbnail is BitmapSource thumb)
            {
                ShowThumbnailPlaceholderIfAvailable(vm, $"Loading from {vm.Item.SourceHost}...");
            }
            else
            {
                PreviewImage.Source = null;
                NoticeTitle.Text = "Loading preview...";
                NoticeSubtitle.Text = vm.Item.SourceHost;
                NoticeBanner.Visibility = Visibility.Visible;
            }

            var bytes = await DownloadRemoteBytesAsync(remoteUrl, ct);
            if (ct.IsCancellationRequested)
                return;

            LoadingPill.Visibility = Visibility.Collapsed;
            if (bytes is { Length: > 0 })
            {
                if (remoteUrl.Contains(".gif", StringComparison.OrdinalIgnoreCase) || IsGifHeader(bytes))
                {
                    NoticeBanner.Visibility = Visibility.Collapsed;
                    await LoadAndPlayGifBytesAsync(bytes, vm, ct, bytes.Length);
                    RestartSlideshowTimerIfActive();
                    StartPrefetchWindow();
                    return;
                }

                var decoded = await Task.Run(() => ExifImageDecoder.Decode(bytes), ct);
                if (ct.IsCancellationRequested)
                    return;

                if (decoded is not null)
                {
                    NoticeBanner.Visibility = Visibility.Collapsed;
                    _currentExifOrientation = decoded.ExifOrientation;
                    _currentFileSizeBytes = bytes.Length;
                    _slideCache[_currentIndex] = new CachedSlide(decoded.Image, decoded.ExifOrientation, bytes.Length);
                    SetPreviewBitmap(decoded.Image, isPlaceholder: false);
                    UpdateHeaderMetadata(vm, decoded.Image.PixelWidth, decoded.Image.PixelHeight, bytes.Length);
                    UpdateInfoHud(vm, decoded.Image.PixelWidth, decoded.Image.PixelHeight, fileSizeBytes: bytes.Length);
                    RestartSlideshowTimerIfActive();
                    StartPrefetchWindow();
                    return;
                }
            }
        }

        if (!ct.IsCancellationRequested)
        {
            LoadingPill.Visibility = Visibility.Collapsed;
            PreviewImage.Source = null;
            _imagePixelW = 0;
            _imagePixelH = 0;
            NoticeTitle.Text = vm.Kind == MediaKind.Video ? "Video Not Downloaded Yet" : "Preview Unavailable";
            NoticeSubtitle.Text = "Download the file to play inline, or press O to view the post in your browser.";
            NoticeBanner.Visibility = Visibility.Visible;
            RestartSlideshowTimerIfActive();
        }
    }

    private void ShowThumbnailPlaceholderIfAvailable(MediaItemViewModel vm, string pillText)
    {
        if (vm.Thumbnail is BitmapSource thumb && thumb.PixelWidth > 0 && thumb.PixelHeight > 0)
        {
            SetPreviewBitmap(thumb, isPlaceholder: true);
            LoadingPillText.Text = pillText;
            LoadingPill.Visibility = Visibility.Visible;
        }
    }

    private void SetPreviewBitmap(BitmapSource bitmap, bool isPlaceholder)
    {
        var upgradingFromPlaceholder = _isShowingPlaceholder && !isPlaceholder;
        _isShowingPlaceholder = isPlaceholder;

        PreviewImage.Source = bitmap;
        _imagePixelW = bitmap.PixelWidth;
        _imagePixelH = bitmap.PixelHeight;

        if (!upgradingFromPlaceholder || !_isCustomZoom)
            _panX = _panY = 0;

        ApplyViewportLayout();
    }

    private void EvictDistantCacheEntries()
    {
        if (_slideCache.Count <= 6)
            return;

        var toRemove = new List<int>();
        foreach (var idx in _slideCache.Keys)
        {
            if (idx < _currentIndex - 2 || idx > _currentIndex + 3)
                toRemove.Add(idx);
        }

        foreach (var idx in toRemove)
            _slideCache.Remove(idx);
    }

    private void StartPrefetchWindow()
    {
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        _prefetchCts = new CancellationTokenSource();
        var ct = _prefetchCts.Token;

        // Prioritize immediate neighbors first: +1, -1, +2, -2, +3
        int[] offsets = [1, -1, 2, -2, 3];
        var targets = new List<(int Index, string Path)>();

        foreach (var delta in offsets)
        {
            var idx = _currentIndex + delta;
            if (idx < 0 || idx >= _items.Count || _slideCache.ContainsKey(idx))
                continue;

            var item = _items[idx];
            if (!item.CanOpenFile || string.IsNullOrWhiteSpace(item.LocalFilePath))
                continue;

            var ext = Path.GetExtension(item.LocalFilePath).ToLowerInvariant();
            if (!ViewerViewportMath.IsSupportedLocalImageExtension(ext))
                continue;

            targets.Add((idx, item.LocalFilePath));
        }

        if (targets.Count == 0)
            return;

        _ = Task.Run(() =>
        {
            foreach (var (idx, path) in targets)
            {
                if (ct.IsCancellationRequested)
                    return;

                try
                {
                    var fi = new FileInfo(path);
                    if (!fi.Exists || fi.Length > 40 * 1024 * 1024)
                        continue;

                    var decoded = ExifImageDecoder.Decode(ReadFileBytesShared(path));
                    if (ct.IsCancellationRequested || decoded is null)
                        continue;

                    var entry = new CachedSlide(decoded.Image, decoded.ExifOrientation, fi.Length);
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested &&
                            idx >= _currentIndex - 2 &&
                            idx <= _currentIndex + 3 &&
                            idx < _items.Count)
                        {
                            _slideCache[idx] = entry;
                        }
                    }, DispatcherPriority.Background);
                }
                catch
                {
                    // Skip unreadable prefetch slide silently
                }
            }
        }, ct);
    }

    // --- Animated GIF & Video Playback ---

    private async Task LoadAndPlayGifBytesAsync(byte[] gifBytes, MediaItemViewModel vm, CancellationToken ct, long? fileSizeBytes = null)
    {
        var decoded = await GifAnimator.DecodeAsync(gifBytes, ct);
        if (ct.IsCancellationRequested)
            return;

        if (decoded is null || decoded.Frames.Count == 0)
        {
            var fallback = await Task.Run(() => ExifImageDecoder.Decode(gifBytes), ct);
            if (!ct.IsCancellationRequested && fallback is not null)
            {
                SetPreviewBitmap(fallback.Image, isPlaceholder: false);
                UpdateHeaderMetadata(vm, fallback.Image.PixelWidth, fallback.Image.PixelHeight, fileSizeBytes);
                UpdateInfoHud(vm, fallback.Image.PixelWidth, fallback.Image.PixelHeight, fileSizeBytes: fileSizeBytes);
            }
            return;
        }

        UpdateHeaderMetadata(vm, decoded.Width, decoded.Height, fileSizeBytes);
        UpdateInfoHud(vm, decoded.Width, decoded.Height, decoded.Frames.Count, fileSizeBytes);

        if (decoded.Frames.Count == 1)
        {
            SetPreviewBitmap(decoded.Frames[0].Image, isPlaceholder: false);
            return;
        }

        _activeGif = decoded;
        _activeGifFrameIndex = 0;
        _isPlayingMedia = true;
        _isVideoActive = false;

        SetPreviewBitmap(decoded.Frames[0].Image, isPlaceholder: false);

        MediaControlsBar.Visibility = Visibility.Visible;
        VolumeControlsPanel.Visibility = Visibility.Collapsed;
        PlayPauseBtn.Content = "Pause";
        SeekSlider.Maximum = Math.Max(1, decoded.Frames.Count - 1);
        SeekSlider.Value = 0;
        TimecodeText.Text = $"Frame 1 / {decoded.Frames.Count}";

        _gifTimer.Interval = ComputeScaledGifDelay(decoded.Frames[0].Delay);
        _gifTimer.Start();
    }

    private TimeSpan ComputeScaledGifDelay(TimeSpan baseDelay)
    {
        var ms = baseDelay.TotalMilliseconds / Math.Max(0.1, _playbackSpeed);
        return TimeSpan.FromMilliseconds(Math.Clamp(ms, 16, 10000));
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
        if (MinimapCard.Visibility == Visibility.Visible)
            MinimapImage.Source = frame.Image;
        _gifTimer.Interval = ComputeScaledGifDelay(frame.Delay);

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
            _slideshowTimer.Stop();
            StageCanvas.Visibility = Visibility.Collapsed;
            MinimapCard.Visibility = Visibility.Collapsed;
            VideoPlayer.Visibility = Visibility.Visible;
            MediaControlsBar.Visibility = Visibility.Visible;
            VolumeControlsPanel.Visibility = Visibility.Visible;

            _isVideoActive = true;
            _isPlayingMedia = true;
            VideoPlayer.Volume = _volume;
            VideoPlayer.IsMuted = _isMuted;
            VideoPlayer.SpeedRatio = _playbackSpeed;
            VideoPlayer.Source = new Uri(Path.GetFullPath(filePath));
            VideoPlayer.Play();
            PlayPauseBtn.Content = "Pause";
            _videoTimer.Start();
        }
        catch (Exception ex)
        {
            StopAllPlayback();
            NoticeTitle.Text = "Inline Video Playback Unavailable";
            NoticeSubtitle.Text = $"{ex.Message} — Press Enter to open in your default player.";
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

    // --- True Pixel-Accurate Viewport Layout, Zoom, Pan, Rotate, Flip & Minimap ---

    private void StageGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isVideoActive && _imagePixelW > 0 && _imagePixelH > 0)
            ApplyViewportLayout();
    }

    private void ResetTransformState(ViewerFitMode mode)
    {
        _fitMode = mode;
        _isCustomZoom = false;
        _rotationAngle = 0;
        _flipH = false;
        _flipV = false;
        _panX = 0;
        _panY = 0;
    }

    private void ApplyViewportLayout()
    {
        if (_imagePixelW <= 0 || _imagePixelH <= 0)
            return;

        var stageW = StageGrid.ActualWidth;
        var stageH = StageGrid.ActualHeight;
        if (stageW <= 1 || stageH <= 1)
            return;

        var (baseW, baseH) = GetBaseImageDipSize();
        PreviewImage.Width = baseW;
        PreviewImage.Height = baseH;
        Canvas.SetLeft(PreviewImage, (stageW - baseW) / 2.0);
        Canvas.SetTop(PreviewImage, (stageH - baseH) / 2.0);

        if (!_isCustomZoom)
            _scale = ViewerViewportMath.ComputeFitScale(baseW, baseH, stageW, stageH, _rotationAngle, _fitMode);

        (_panX, _panY) = ViewerViewportMath.ClampPan(_panX, _panY, baseW, baseH, _rotationAngle, _scale, stageW, stageH);

        ImageFlip.ScaleX = _flipH ? -1.0 : 1.0;
        ImageFlip.ScaleY = _flipV ? -1.0 : 1.0;
        ImageRotate.Angle = _rotationAngle;
        ImageScale.ScaleX = _scale;
        ImageScale.ScaleY = _scale;
        ImageTranslate.X = _panX;
        ImageTranslate.Y = _panY;

        UpdateZoomUiAndMinimap(baseW, baseH, stageW, stageH);
    }

    private void UpdateZoomUiAndMinimap(double baseW, double baseH, double stageW, double stageH)
    {
        var pct = Math.Round(_scale * 100.0);
        ZoomReadoutBtn.Content = _isCustomZoom
            ? $"{pct:0}%"
            : _fitMode switch
            {
                ViewerFitMode.ActualPixels => "1:1 · 100%",
                ViewerFitMode.FitWidth => $"W · {pct:0}%",
                ViewerFitMode.FitHeight => $"H · {pct:0}%",
                _ => $"Fit · {pct:0}%"
            };

        var (effW, effH) = ViewerViewportMath.GetEffectiveDimensions(baseW, baseH, _rotationAngle);
        var canPan = effW * _scale > stageW + 1 || effH * _scale > stageH + 1;
        if (!_isPanning && StageGrid.Cursor != Cursors.None)
            StageGrid.Cursor = canPan ? Cursors.Hand : Cursors.Arrow;

        // Update Zoom Minimap
        if (_isVideoActive || PreviewImage.Source is null || !canPan || _isShowingPlaceholder)
        {
            MinimapCard.Visibility = Visibility.Collapsed;
            return;
        }

        const double maxMapW = 148;
        const double maxMapH = 104;
        var mapScale = Math.Min(maxMapW / effW, maxMapH / effH);
        var mapW = Math.Max(36, Math.Round(effW * mapScale));
        var mapH = Math.Max(28, Math.Round(effH * mapScale));

        var rect = ViewerViewportMath.ComputeMinimapRect(_panX, _panY, baseW, baseH, _rotationAngle, _scale, stageW, stageH, mapW, mapH);
        if (!rect.IsVisible)
        {
            MinimapCard.Visibility = Visibility.Collapsed;
            return;
        }

        if (!ReferenceEquals(_minimapSource, PreviewImage.Source) ||
            _minimapRotation != _rotationAngle ||
            _minimapFlipH != _flipH ||
            _minimapFlipV != _flipV ||
            Math.Abs(MinimapViewportHost.Width - mapW) > 0.5 ||
            Math.Abs(MinimapViewportHost.Height - mapH) > 0.5)
        {
            _minimapSource = PreviewImage.Source;
            _minimapRotation = _rotationAngle;
            _minimapFlipH = _flipH;
            _minimapFlipV = _flipV;

            MinimapViewportHost.Width = mapW;
            MinimapViewportHost.Height = mapH;
            MinimapImage.Source = PreviewImage.Source;

            var tg = new TransformGroup();
            tg.Children.Add(new ScaleTransform(_flipH ? -1 : 1, _flipV ? -1 : 1));
            tg.Children.Add(new RotateTransform(_rotationAngle));
            MinimapImage.LayoutTransform = tg;
            MinimapImage.RenderTransform = Transform.Identity;
        }

        MinimapViewportBox.Width = Math.Max(8, rect.Width);
        MinimapViewportBox.Height = Math.Max(8, rect.Height);
        Canvas.SetLeft(MinimapViewportBox, rect.Left);
        Canvas.SetTop(MinimapViewportBox, rect.Top);
        MinimapCard.Visibility = Visibility.Visible;
    }

    private void SetFitMode(ViewerFitMode mode, bool showToast)
    {
        if (_isVideoActive || PreviewImage.Source is null)
            return;

        _fitMode = mode;
        _isCustomZoom = false;
        _panX = 0;
        _panY = 0;
        ApplyViewportLayout();

        if (showToast)
        {
            var label = mode switch
            {
                ViewerFitMode.ActualPixels => "1:1 Actual Pixels (100%)",
                ViewerFitMode.FitWidth => $"Fit Width ({Math.Round(_scale * 100)}%)",
                ViewerFitMode.FitHeight => $"Fit Height ({Math.Round(_scale * 100)}%)",
                _ => $"Fit to Window ({Math.Round(_scale * 100)}%)"
            };
            ShowToast(label);
        }
    }

    private void ApplyZoom(double targetScale, Point? cursorAnchor = null)
    {
        if (_isVideoActive || _imagePixelW <= 0 || _imagePixelH <= 0)
            return;

        var stageW = StageGrid.ActualWidth;
        var stageH = StageGrid.ActualHeight;
        if (stageW <= 1 || stageH <= 1)
            return;

        var (baseW, baseH) = GetBaseImageDipSize();
        var fitScale = ViewerViewportMath.ComputeFitScale(baseW, baseH, stageW, stageH, _rotationAngle, ViewerFitMode.FitScreen);

        // Gently snap to exact 1:1 (100%) or Fit when crossing right over them
        if (Math.Abs(targetScale - 1.0) < 0.025)
            targetScale = 1.0;

        var anchor = cursorAnchor ?? new Point(stageW / 2.0, stageH / 2.0);
        var (newScale, newPanX, newPanY) = ViewerViewportMath.ComputeZoomToPoint(
            _scale, targetScale, _panX, _panY, anchor.X, anchor.Y, stageW, stageH);

        _scale = newScale;
        _panX = newPanX;
        _panY = newPanY;

        if (Math.Abs(_scale - fitScale) < 0.015 && cursorAnchor is null)
        {
            _fitMode = ViewerFitMode.FitScreen;
            _isCustomZoom = false;
        }
        else if (Math.Abs(_scale - 1.0) < 0.005)
        {
            _fitMode = ViewerFitMode.ActualPixels;
            _isCustomZoom = true;
        }
        else
        {
            _isCustomZoom = true;
        }

        ApplyViewportLayout();
        if (InfoHudPanel.Visibility == Visibility.Visible && Current is not null)
            UpdateInfoHud(Current, (int)_imagePixelW, (int)_imagePixelH, _activeGif?.Frames.Count, _currentFileSizeBytes);
    }

    // --- Stage Mouse Interaction & Auto-Hide Chrome ---

    private void WakeChromeAndRestartIdleTimer()
    {
        PrevBtn.Opacity = PrevBtn.IsEnabled ? 0.85 : 0.25;
        NextBtn.Opacity = NextBtn.IsEnabled ? 0.85 : 0.25;
        if (_isFullscreen)
            ExitFullscreenFloatingBtn.Visibility = Visibility.Visible;

        if (StageGrid.Cursor == Cursors.None)
        {
            var (baseW, baseH) = GetBaseImageDipSize();
            var (effW, effH) = ViewerViewportMath.GetEffectiveDimensions(baseW, baseH, _rotationAngle);
            var canPan = !_isVideoActive && (effW * _scale > StageGrid.ActualWidth + 1 || effH * _scale > StageGrid.ActualHeight + 1);
            StageGrid.Cursor = canPan ? Cursors.Hand : Cursors.Arrow;
        }

        _idleTimer.Stop();
        _idleTimer.Start();
    }

    private void IdleTimer_Tick(object? sender, EventArgs e)
    {
        _idleTimer.Stop();
        if (_isPanning || _isDraggingMinimap)
            return;

        if (PrevBtn.IsMouseOver || NextBtn.IsMouseOver || ExitFullscreenFloatingBtn.IsMouseOver || MinimapCard.IsMouseOver)
            return;

        PrevBtn.Opacity = 0;
        NextBtn.Opacity = 0;

        if (_isFullscreen)
        {
            ExitFullscreenFloatingBtn.Visibility = Visibility.Collapsed;
            if (StageGrid.IsMouseOver)
                StageGrid.Cursor = Cursors.None;
        }
    }

    private void Stage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isVideoActive)
        {
            // Mouse wheel over video adjusts volume cleanly
            SetVolume(_volume + (e.Delta > 0 ? 0.05 : -0.05), showToast: true);
            e.Handled = true;
            return;
        }

        if (PreviewImage.Source is null)
            return;

        var factor = e.Delta > 0 ? 1.18 : 1.0 / 1.18;
        ApplyZoom(_scale * factor, e.GetPosition(StageGrid));
        e.Handled = true;
    }

    private void Stage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        WakeChromeAndRestartIdleTimer();

        if (_isVideoActive)
        {
            if (e.ClickCount == 2)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
            else if (e.ClickCount == 1)
            {
                TogglePlayPause();
                e.Handled = true;
            }
            return;
        }

        if (PreviewImage.Source is null)
            return;

        var (baseW, baseH) = GetBaseImageDipSize();
        var stageW = StageGrid.ActualWidth;
        var stageH = StageGrid.ActualHeight;
        var fitScale = ViewerViewportMath.ComputeFitScale(baseW, baseH, stageW, stageH, _rotationAngle, ViewerFitMode.FitScreen);

        if (e.ClickCount == 2)
        {
            if (_isCustomZoom || _fitMode != ViewerFitMode.FitScreen || Math.Abs(_scale - fitScale) > 0.03)
            {
                SetFitMode(ViewerFitMode.FitScreen, showToast: true);
            }
            else
            {
                // Smart zoom: high-res photos snap straight to 1:1 actual pixels; smaller images zoom 2.2x
                var target = fitScale < 0.92 ? 1.0 : fitScale * 2.2;
                ApplyZoom(target, e.GetPosition(StageGrid));
                ShowToast(Math.Abs(_scale - 1.0) < 0.01 ? "1:1 Actual Pixels" : $"Zoom {Math.Round(_scale * 100)}%");
            }
            e.Handled = true;
            return;
        }

        var (effW, effH) = ViewerViewportMath.GetEffectiveDimensions(baseW, baseH, _rotationAngle);
        if (effW * _scale > stageW + 1 || effH * _scale > stageH + 1)
        {
            _isPanning = true;
            _panStartPoint = e.GetPosition(StageGrid);
            _panOriginX = _panX;
            _panOriginY = _panY;
            StageGrid.CaptureMouse();
            StageGrid.Cursor = Cursors.SizeAll;
            e.Handled = true;
        }
    }

    private void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        WakeChromeAndRestartIdleTimer();

        if (!_isPanning)
            return;

        var current = e.GetPosition(StageGrid);
        _panX = _panOriginX + (current.X - _panStartPoint.X);
        _panY = _panOriginY + (current.Y - _panStartPoint.Y);
        ApplyViewportLayout();
    }

    private void Stage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning)
            return;

        _isPanning = false;
        StageGrid.ReleaseMouseCapture();
        ApplyViewportLayout();
    }

    private void Stage_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isPanning && !_isFullscreen)
        {
            PrevBtn.Opacity = 0.25;
            NextBtn.Opacity = 0.25;
        }
    }

    // --- Interactive Zoom Minimap Panning ---

    private void Minimap_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingMinimap = true;
        MinimapCard.CaptureMouse();
        PanFromMinimapPoint(e.GetPosition(MinimapViewportHost));
        e.Handled = true;
    }

    private void Minimap_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingMinimap)
            return;

        PanFromMinimapPoint(e.GetPosition(MinimapViewportHost));
        e.Handled = true;
    }

    private void Minimap_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingMinimap)
            return;

        _isDraggingMinimap = false;
        MinimapCard.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void PanFromMinimapPoint(Point p)
    {
        var mapW = MinimapViewportHost.ActualWidth;
        var mapH = MinimapViewportHost.ActualHeight;
        if (mapW <= 1 || mapH <= 1 || _imagePixelW <= 0 || _imagePixelH <= 0)
            return;

        var (baseW, baseH) = GetBaseImageDipSize();
        var (effW, effH) = ViewerViewportMath.GetEffectiveDimensions(baseW, baseH, _rotationAngle);
        var renderedW = effW * _scale;
        var renderedH = effH * _scale;

        var fracX = Math.Clamp(p.X / mapW, 0.0, 1.0);
        var fracY = Math.Clamp(p.Y / mapH, 0.0, 1.0);

        // Center the stage on the clicked fraction of the rendered image
        _panX = (0.5 - fracX) * renderedW;
        _panY = (0.5 - fracY) * renderedH;
        ApplyViewportLayout();
    }

    // --- Toolbar & Transform Handlers ---

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ApplyZoom(_scale * 1.25);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ApplyZoom(_scale / 1.25);
    private void FitScreen_Click(object sender, RoutedEventArgs e) => SetFitMode(ViewerFitMode.FitScreen, showToast: true);
    private void ActualPixels_Click(object sender, RoutedEventArgs e) => SetFitMode(ViewerFitMode.ActualPixels, showToast: true);
    private void FitWidth_Click(object sender, RoutedEventArgs e) => SetFitMode(ViewerFitMode.FitWidth, showToast: true);
    private void FitHeight_Click(object sender, RoutedEventArgs e) => SetFitMode(ViewerFitMode.FitHeight, showToast: true);

    private void ZoomToggleFitActual_Click(object sender, RoutedEventArgs e)
    {
        if (_fitMode == ViewerFitMode.ActualPixels && !_isCustomZoom)
            SetFitMode(ViewerFitMode.FitScreen, showToast: true);
        else
            SetFitMode(ViewerFitMode.ActualPixels, showToast: true);
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        ResetTransformState(ViewerFitMode.FitScreen);
        ApplyViewportLayout();
        ShowToast("View reset to Fit");
    }

    private void RotateLeft_Click(object sender, RoutedEventArgs e)
    {
        if (_isVideoActive || PreviewImage.Source is null) return;
        _rotationAngle = ViewerViewportMath.NormalizeRotation(_rotationAngle - 90);
        if (!_isCustomZoom) _panX = _panY = 0;
        ApplyViewportLayout();
        ShowToast($"Rotated {_rotationAngle}°");
    }

    private void RotateRight_Click(object sender, RoutedEventArgs e)
    {
        if (_isVideoActive || PreviewImage.Source is null) return;
        _rotationAngle = ViewerViewportMath.NormalizeRotation(_rotationAngle + 90);
        if (!_isCustomZoom) _panX = _panY = 0;
        ApplyViewportLayout();
        ShowToast($"Rotated {_rotationAngle}°");
    }

    private void FlipH_Click(object sender, RoutedEventArgs e)
    {
        if (_isVideoActive || PreviewImage.Source is null) return;
        _flipH = !_flipH;
        ApplyViewportLayout();
        ShowToast(_flipH ? "Flipped Horizontal" : "Horizontal Flip Off");
    }

    private void FlipV_Click(object sender, RoutedEventArgs e)
    {
        if (_isVideoActive || PreviewImage.Source is null) return;
        _flipV = !_flipV;
        ApplyViewportLayout();
        ShowToast(_flipV ? "Flipped Vertical" : "Vertical Flip Off");
    }

    // --- Fullscreen, Slideshow, Copy, Info HUD, Delete ---

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _savedWindowStyle = WindowStyle;
            _savedWindowState = WindowState;
            _savedResizeMode = ResizeMode;
            _savedNormalBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;

            HeaderBar.Visibility = Visibility.Collapsed;
            FooterBar.Visibility = Visibility.Collapsed;
            FilmstripBar.Visibility = Visibility.Collapsed;
            ExitFullscreenFloatingBtn.Visibility = Visibility.Visible;

            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
            FullscreenBtn.Content = "Exit Full";
            WakeChromeAndRestartIdleTimer();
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
            StageGrid.Cursor = Cursors.Arrow;
            if (Current is not null)
                UpdateFilmstrip(Current);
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
        if (!_isInitialized) return;
        if (SlideshowIntervalCombo?.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out var sec))
        {
            _slideshowSeconds = Math.Clamp(sec, 2, 60);
            if (_isSlideshowActive)
            {
                _slideshowTimer.Interval = TimeSpan.FromSeconds(_slideshowSeconds);
                ShowToast($"Slideshow: {_slideshowSeconds}s");
            }
        }
    }

    private void CopyCurrentImageToClipboard()
    {
        try
        {
            if (!_isVideoActive && PreviewImage.Source is BitmapSource bmp)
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

    private void CopyCurrentPathToClipboard()
    {
        var text = Current?.CanOpenFile == true ? Current.LocalFilePath : Current?.Item.MediaUrl;
        if (string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            Clipboard.SetText(text);
            ShowToast("Path copied to clipboard");
        }
        catch
        {
            ShowToast("Clipboard busy — try again");
        }
    }

    private void CopyImage_Click(object sender, RoutedEventArgs e) => CopyCurrentImageToClipboard();
    private void CopyPath_Click(object sender, RoutedEventArgs e) => CopyCurrentPathToClipboard();

    private void ToggleInfoHud()
    {
        InfoHudPanel.Visibility = InfoHudPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (InfoHudPanel.Visibility == Visibility.Visible && Current is not null)
        {
            UpdateInfoHud(
                Current,
                _imagePixelW > 0 ? (int)_imagePixelW : null,
                _imagePixelH > 0 ? (int)_imagePixelH : null,
                _activeGif?.Frames.Count,
                _currentFileSizeBytes);
        }
    }

    private void InfoHud_Click(object sender, RoutedEventArgs e) => ToggleInfoHud();

    private void UpdateHeaderMetadata(MediaItemViewModel vm, int? pixelW, int? pixelH, long? fileSizeBytes)
    {
        TitleText.Text = vm.Title;
        var w = pixelW ?? vm.Item.Width;
        var h = pixelH ?? vm.Item.Height;
        var dims = w is > 0 && h is > 0 ? $"  •  {w}×{h}" : string.Empty;
        var size = fileSizeBytes is > 0 ? $"  •  {FileNameHelper.FormatBytes(fileSizeBytes.Value)}" : string.Empty;
        var score = vm.Item.Score > 0 ? $"  •  ▲ {vm.Item.Score:N0}" : string.Empty;
        var flair = !string.IsNullOrWhiteSpace(vm.Item.Flair) ? $"  •  [{vm.Item.Flair}]" : string.Empty;
        SubtitleText.Text = $"{vm.KindBadge}  •  {vm.SubredditDisplay}  •  {vm.AuthorDisplay}{dims}{size}{score}{flair}";
    }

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
            lines.Add($"Resolution: {w} × {h} px  ({Math.Round(_scale * 100)}% zoom)");

        if (_currentExifOrientation > 1)
            lines.Add($"EXIF Orientation: #{_currentExifOrientation} (auto-corrected)");

        if (gifFrames is > 1)
            lines.Add($"Animation: {gifFrames} frames  ({Math.Round(_playbackSpeed, 2):0.##}× speed)");
        else if (_isVideoActive && VideoPlayer.NaturalDuration.HasTimeSpan)
            lines.Add($"Duration: {FormatTime(VideoPlayer.NaturalDuration.TimeSpan)}  ({Math.Round(_playbackSpeed, 2):0.##}× speed)");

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

    private void DeleteCurrentFile()
    {
        var vm = Current;
        if (vm is null || !vm.CanOpenFile || string.IsNullOrWhiteSpace(vm.LocalFilePath))
            return;

        var path = vm.LocalFilePath;
        var fileName = Path.GetFileName(path);
        var usesRecycleBin = RecycleBinHelper.SupportsRecycleBin(path);

        var prompt = usesRecycleBin
            ? $"Move '{fileName}' to the Windows Recycle Bin?"
            : $"Permanently delete '{fileName}' from network storage?\n\n(Network shares do not have a Recycle Bin.)";

        var confirm = MessageBox.Show(
            this,
            prompt,
            usesRecycleBin ? "Move to Recycle Bin" : "Delete File",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
            return;

        // Release any open MediaElement video file handle BEFORE deleting!
        StopAllPlayback();
        PreviewImage.Source = null;

        var deletedIndex = _currentIndex;
        _items.RemoveAt(deletedIndex);
        _slideCache.Clear();
        _activeFilmstripKey = string.Empty;
        _filmstripBorders.Clear();
        _highlightedFilmstripIndex = -1;

        _options.OnItemDeleted?.Invoke(vm);

        if (_items.Count == 0)
        {
            Close();
            return;
        }

        _currentIndex = Math.Clamp(deletedIndex, 0, _items.Count - 1);
        _ = ShowCurrentAsync();
        ShowToast(usesRecycleBin ? $"Recycled {fileName}" : $"Deleted {fileName}");
    }

    private void Delete_Click(object sender, RoutedEventArgs e) => DeleteCurrentFile();

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBadge.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // --- Smart Gallery & Windowed Neighbor Filmstrip ---

    private void FilmstripToggle_Click(object sender, RoutedEventArgs e)
    {
        _showFilmstripForAll = !_showFilmstripForAll;
        UpdateFilmstripToggleVisual();
        _activeFilmstripKey = string.Empty;
        if (Current is not null)
            UpdateFilmstrip(Current);
        ShowToast(_showFilmstripForAll ? "Filmstrip: All Items" : "Filmstrip: Galleries Only");
    }

    private void UpdateFilmstripToggleVisual()
    {
        FilmstripToggleBtn.Content = _showFilmstripForAll ? "Strip: All" : "Filmstrip";
    }

    private void UpdateFilmstrip(MediaItemViewModel active)
    {
        if (_isFullscreen)
        {
            FilmstripBar.Visibility = Visibility.Collapsed;
            return;
        }

        // Check if current item belongs to a multi-item gallery
        List<(int Index, MediaItemViewModel Vm)>? stripItems = null;
        string stripKey = string.Empty;
        string labelText = string.Empty;

        if (!string.IsNullOrWhiteSpace(active.Item.PostId))
        {
            var siblings = new List<(int Index, MediaItemViewModel Vm)>();
            for (var i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i].Item.PostId, active.Item.PostId, StringComparison.OrdinalIgnoreCase))
                    siblings.Add((i, _items[i]));
            }

            if (siblings.Count > 1)
            {
                stripItems = siblings;
                stripKey = $"gal:{active.Item.PostId}:{siblings.Count}";
                var posInGal = siblings.FindIndex(s => s.Index == _currentIndex) + 1;
                labelText = $"Gallery {posInGal}/{siblings.Count}";
            }
        }

        if (stripItems is null && _showFilmstripForAll && _items.Count > 1)
        {
            var (start, end) = ViewerViewportMath.GetFilmstripWindowRange(_items.Count, _currentIndex, maxItems: 35);
            stripItems = new List<(int, MediaItemViewModel)>(end - start + 1);
            for (var i = start; i <= end; i++)
                stripItems.Add((i, _items[i]));
            stripKey = $"all:{start}:{end}:{_items.Count}";
            labelText = $"Strip {_currentIndex + 1}/{_items.Count}";
        }

        if (stripItems is null || stripItems.Count <= 1)
        {
            FilmstripBar.Visibility = Visibility.Collapsed;
            return;
        }

        FilmstripBar.Visibility = Visibility.Visible;
        FilmstripLabel.Text = labelText;

        var accent = (Brush)FindResource("AccentPrimaryBrush");
        var subtle = (Brush)FindResource("BorderSubtleBrush");

        // Fast path: same strip already built — just move the highlight border & scroll into view!
        if (stripKey == _activeFilmstripKey && _filmstripBorders.ContainsKey(_currentIndex))
        {
            if (_filmstripBorders.TryGetValue(_highlightedFilmstripIndex, out var oldBorder))
            {
                oldBorder.BorderBrush = subtle;
                oldBorder.BorderThickness = new Thickness(1);
            }

            var newBorder = _filmstripBorders[_currentIndex];
            newBorder.BorderBrush = accent;
            newBorder.BorderThickness = new Thickness(2);
            _highlightedFilmstripIndex = _currentIndex;
            newBorder.BringIntoView();
            return;
        }

        // Rebuild strip for the new gallery/window and lazy-load missing thumbnails
        _filmstripThumbCts?.Cancel();
        _filmstripThumbCts?.Dispose();
        _filmstripThumbCts = new CancellationTokenSource();
        var thumbCt = _filmstripThumbCts.Token;

        FilmstripPanel.Children.Clear();
        _filmstripBorders.Clear();
        _activeFilmstripKey = stripKey;
        _highlightedFilmstripIndex = _currentIndex;

        var surfaceBrush = (Brush)FindResource("BgSurfaceBrush");
        var secondaryBrush = (Brush)FindResource("TextSecondaryBrush");
        var missingThumbs = new List<(Border Slot, MediaItemViewModel Vm)>();
        Border? activeBorder = null;

        foreach (var (idx, sib) in stripItems)
        {
            var isCurrent = idx == _currentIndex;
            var border = new Border
            {
                Width = 60,
                Height = 46,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 0, 6, 0),
                BorderBrush = isCurrent ? accent : subtle,
                BorderThickness = new Thickness(isCurrent ? 2 : 1),
                Background = surfaceBrush,
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                ToolTip = sib.Item.GalleryTotal > 1
                    ? $"Slide {sib.Item.GalleryIndex}/{sib.Item.GalleryTotal} — {sib.Title}"
                    : $"#{idx + 1} — {sib.Title}"
            };

            if (sib.Thumbnail is not null)
            {
                border.Child = new Image { Source = sib.Thumbnail, Stretch = Stretch.UniformToFill };
            }
            else
            {
                border.Child = new TextBlock
                {
                    Text = sib.Item.GalleryTotal > 1 ? $"{sib.Item.GalleryIndex}" : $"{idx + 1}",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = secondaryBrush
                };
                missingThumbs.Add((border, sib));
            }

            var targetIdx = idx;
            border.MouseLeftButtonUp += (_, _) =>
            {
                _currentIndex = targetIdx;
                _ = ShowCurrentAsync();
            };

            _filmstripBorders[idx] = border;
            FilmstripPanel.Children.Add(border);
            if (isCurrent)
                activeBorder = border;
        }

        if (activeBorder is not null)
            Dispatcher.InvokeAsync(() => activeBorder.BringIntoView(), DispatcherPriority.Loaded);

        if (missingThumbs.Count > 0 && _options.ThumbnailLoader is { } loader)
            _ = HydrateFilmstripThumbnailsAsync(missingThumbs, loader, thumbCt);
    }

    private async Task HydrateFilmstripThumbnailsAsync(
        List<(Border Slot, MediaItemViewModel Vm)> slots,
        ThumbnailLoader loader,
        CancellationToken ct)
    {
        foreach (var (slot, vm) in slots)
        {
            if (ct.IsCancellationRequested)
                return;

            try
            {
                ImageSource? img = null;
                if (vm.CanOpenFile && !string.IsNullOrWhiteSpace(vm.LocalFilePath))
                {
                    var ext = Path.GetExtension(vm.LocalFilePath).ToLowerInvariant();
                    if (ViewerViewportMath.IsSupportedLocalImageExtension(ext) || ext == ".gif")
                        img = await loader.LoadLocalAsync(vm.LocalFilePath, ct);
                }

                if (img is null && !string.IsNullOrWhiteSpace(vm.Item.ThumbnailUrl))
                    img = await loader.LoadAsync(vm.Item.ThumbnailUrl, _userAgent, ct);

                if (ct.IsCancellationRequested || img is null)
                    continue;

                await Dispatcher.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested)
                        slot.Child = new Image { Source = img, Stretch = Stretch.UniformToFill };
                }, DispatcherPriority.Background);
            }
            catch
            {
                // Ignore individual filmstrip thumb decode error
            }
        }
    }

    private void FilmstripScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        FilmstripScroll.ScrollToHorizontalOffset(FilmstripScroll.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    // --- Video / GIF Transport Events ---

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        VideoPlayer.Volume = _volume;
        VideoPlayer.IsMuted = _isMuted;
        VideoPlayer.SpeedRatio = _playbackSpeed;

        if (VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            var total = VideoPlayer.NaturalDuration.TimeSpan;
            SeekSlider.Maximum = Math.Max(0.1, total.TotalSeconds);
            TimecodeText.Text = $"00:00 / {FormatTime(total)}";
            if (InfoHudPanel.Visibility == Visibility.Visible && Current is not null)
                UpdateInfoHud(Current, VideoPlayer.NaturalVideoWidth, VideoPlayer.NaturalVideoHeight, fileSizeBytes: _currentFileSizeBytes);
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
        StageCanvas.Visibility = Visibility.Visible;
        if (Current?.Thumbnail is BitmapSource thumb)
            SetPreviewBitmap(thumb, isPlaceholder: false);
        NoticeTitle.Text = "Codec Not Supported Inline";
        NoticeSubtitle.Text = "Press Enter to open in your default video player.";
        NoticeBanner.Visibility = Visibility.Visible;
    }

    private void VideoTimer_Tick(object? sender, EventArgs e)
    {
        if (_isDraggingSeek)
        {
            if (Mouse.LeftButton == MouseButtonState.Pressed)
                return;
            _isDraggingSeek = false;
        }

        if (!VideoPlayer.NaturalDuration.HasTimeSpan)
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

    private void StepFrame(int delta)
    {
        if (_activeGif is not null)
        {
            if (_isPlayingMedia)
            {
                _gifTimer.Stop();
                _isPlayingMedia = false;
                PlayPauseBtn.Content = "Play";
            }

            var count = _activeGif.Frames.Count;
            var next = (_activeGifFrameIndex + delta + count) % count;
            _activeGifFrameIndex = next;
            PreviewImage.Source = _activeGif.Frames[next].Image;
            SeekSlider.Value = next;
            TimecodeText.Text = $"Frame {next + 1} / {count}";
        }
        else if (_isVideoActive && VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            if (_isPlayingMedia)
            {
                VideoPlayer.Pause();
                _isPlayingMedia = false;
                PlayPauseBtn.Content = "Play";
            }

            var dur = VideoPlayer.NaturalDuration.TimeSpan;
            var target = VideoPlayer.Position + TimeSpan.FromMilliseconds(delta * 33.333);
            target = TimeSpan.FromMilliseconds(Math.Clamp(target.TotalMilliseconds, 0, dur.TotalMilliseconds));
            VideoPlayer.Position = target;
            SeekSlider.Value = Math.Clamp(target.TotalSeconds, 0, SeekSlider.Maximum);
            TimecodeText.Text = $"{FormatTime(target)} / {FormatTime(dur)}";
        }
    }

    private void SeekRelative(double secondsDelta, int gifFramesDelta)
    {
        if (_isVideoActive && VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            var dur = VideoPlayer.NaturalDuration.TimeSpan;
            var target = TimeSpan.FromSeconds(Math.Clamp(VideoPlayer.Position.TotalSeconds + secondsDelta, 0, dur.TotalSeconds));
            VideoPlayer.Position = target;
            SeekSlider.Value = Math.Clamp(target.TotalSeconds, 0, SeekSlider.Maximum);
            TimecodeText.Text = $"{FormatTime(target)} / {FormatTime(dur)}";
            ShowToast(secondsDelta > 0 ? $"+{secondsDelta:0}s" : $"{secondsDelta:0}s");
        }
        else if (_activeGif is not null)
        {
            StepFrame(gifFramesDelta);
        }
    }

    private void StepBack_Click(object sender, RoutedEventArgs e) => StepFrame(-1);
    private void StepForward_Click(object sender, RoutedEventArgs e) => StepFrame(1);

    private void SpeedCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        if (SpeedCombo?.SelectedItem is ComboBoxItem { Tag: string tag } &&
            double.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out var speed))
        {
            _playbackSpeed = Math.Clamp(speed, 0.25, 4.0);
            if (_isVideoActive)
                VideoPlayer.SpeedRatio = _playbackSpeed;
            else if (_activeGif is not null && _activeGifFrameIndex < _activeGif.Frames.Count)
                _gifTimer.Interval = ComputeScaledGifDelay(_activeGif.Frames[_activeGifFrameIndex].Delay);

            ShowToast($"Speed {_playbackSpeed:0.##}×");
        }
    }

    private void SetVolume(double newVolume, bool showToast)
    {
        _volume = Math.Clamp(newVolume, 0.0, 1.0);
        if (_volume > 0 && _isMuted)
        {
            _isMuted = false;
            VideoPlayer.IsMuted = false;
            MuteBtn.Content = "🔊";
        }

        VideoPlayer.Volume = _volume;
        _suppressVolumeEvent = true;
        VolumeSlider.Value = _volume;
        _suppressVolumeEvent = false;

        if (showToast)
            ShowToast($"Volume {Math.Round(_volume * 100)}%");
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeEvent || !_isInitialized)
            return;

        SetVolume(e.NewValue, showToast: false);
    }

    private void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();

    private void ToggleMute()
    {
        if (!_isVideoActive) return;
        _isMuted = !_isMuted;
        VideoPlayer.IsMuted = _isMuted;
        MuteBtn.Content = _isMuted ? "🔇" : "🔊";
        ShowToast(_isMuted ? "Muted" : $"Unmuted ({Math.Round(_volume * 100)}%)");
    }

    private void SeekSlider_DragStart(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSeek = true;
        // Support instant click-to-seek on track immediately
        Dispatcher.InvokeAsync(() =>
        {
            if (_isDraggingSeek)
                ApplySeekPosition(SeekSlider.Value);
        }, DispatcherPriority.Input);
    }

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
            var target = TimeSpan.FromSeconds(Math.Clamp(value, 0, VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds));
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

    // --- Keyboard Navigation ---

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        if (ctrl && shift && e.Key == Key.C)
        {
            CopyCurrentPathToClipboard();
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.C)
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
                if (_isVideoActive || _activeGif is not null)
                    TogglePlayPause();
                else if (_currentIndex < _items.Count - 1)
                {
                    _currentIndex++;
                    _ = ShowCurrentAsync();
                }
                e.Handled = true;
                break;
            case Key.K:
                TogglePlayPause();
                e.Handled = true;
                break;
            case Key.OemComma:
                StepFrame(-1);
                e.Handled = true;
                break;
            case Key.OemPeriod:
                StepFrame(1);
                e.Handled = true;
                break;
            case Key.J:
                SeekRelative(-5, -10);
                e.Handled = true;
                break;
            case Key.L:
                SeekRelative(5, 10);
                e.Handled = true;
                break;
            case Key.M:
                ToggleMute();
                e.Handled = true;
                break;
            case Key.Up when _isVideoActive:
                SetVolume(_volume + 0.1, showToast: true);
                e.Handled = true;
                break;
            case Key.Down when _isVideoActive:
                SetVolume(_volume - 0.1, showToast: true);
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
            case Key.G:
                FilmstripToggle_Click(sender, e);
                e.Handled = true;
                break;
            case Key.I:
                ToggleInfoHud();
                e.Handled = true;
                break;
            case Key.OemPlus or Key.Add:
                ApplyZoom(_scale * 1.25);
                e.Handled = true;
                break;
            case Key.OemMinus or Key.Subtract:
                ApplyZoom(_scale / 1.25);
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0:
                SetFitMode(ViewerFitMode.FitScreen, showToast: true);
                e.Handled = true;
                break;
            case Key.D1 or Key.NumPad1:
                SetFitMode(ViewerFitMode.ActualPixels, showToast: true);
                e.Handled = true;
                break;
            case Key.D2 or Key.NumPad2:
                SetFitMode(ViewerFitMode.FitWidth, showToast: true);
                e.Handled = true;
                break;
            case Key.D3 or Key.NumPad3:
                SetFitMode(ViewerFitMode.FitHeight, showToast: true);
                e.Handled = true;
                break;
            case Key.R:
                ResetAll_Click(sender, e);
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
            case Key.H:
                FlipH_Click(sender, e);
                e.Handled = true;
                break;
            case Key.V:
                FlipV_Click(sender, e);
                e.Handled = true;
                break;
            case Key.Left or Key.PageUp when _currentIndex > 0:
                _currentIndex--;
                _ = ShowCurrentAsync();
                e.Handled = true;
                break;
            case Key.Right or Key.PageDown when _currentIndex < _items.Count - 1:
                _currentIndex++;
                _ = ShowCurrentAsync();
                e.Handled = true;
                break;
            case Key.Home when _items.Count > 0 && _currentIndex != 0:
                _currentIndex = 0;
                _ = ShowCurrentAsync();
                e.Handled = true;
                break;
            case Key.End when _items.Count > 0 && _currentIndex != _items.Count - 1:
                _currentIndex = _items.Count - 1;
                _ = ShowCurrentAsync();
                e.Handled = true;
                break;
            case Key.Delete:
                DeleteCurrentFile();
                e.Handled = true;
                break;
            case Key.E:
                Current?.RevealInExplorer();
                e.Handled = true;
                break;
            case Key.O:
                Current?.OpenPostInBrowser();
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

    // --- Helpers ---

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var obj in combo.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");

    private static bool IsGifHeader(byte[] bytes) =>
        bytes.Length >= 6 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F';

    private static byte[] ReadFileBytesShared(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        using var ms = new MemoryStream((int)Math.Min(fs.Length, int.MaxValue));
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private async Task<byte[]?> DownloadRemoteBytesAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(_userAgent) ? "windows:RedditMediaDownloader:v3.3.0" : _userAgent);
            using var resp = await PreviewHttp.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            return bytes.Length is > 0 and <= 35 * 1024 * 1024 ? bytes : null;
        }
        catch
        {
            return null;
        }
    }
}
