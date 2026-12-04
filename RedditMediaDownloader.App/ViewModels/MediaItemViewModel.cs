using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using RedditMediaDownloader.App.Infrastructure;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.App.ViewModels;

public sealed class MediaItemViewModel : ObservableObject
{
    private readonly Action? _selectionChangedCallback;
    private readonly Func<bool> _preferWindowsPhotos;

    private bool _isSelected = true;
    private DownloadStatus _status = DownloadStatus.Queued;
    private double _progressPercent;
    private string _statusText = "Queued";
    private string? _localFilePath;
    private string? _errorMessage;
    private ImageSource? _thumbnail;
    private bool _thumbnailLoadRequested;

    public MediaItemViewModel(
        MediaItem item,
        Func<bool> preferWindowsPhotos,
        Action? selectionChangedCallback = null)
    {
        Item = item;
        _preferWindowsPhotos = preferWindowsPhotos;
        _selectionChangedCallback = selectionChangedCallback;

        OpenFileCommand = new RelayCommand(OpenFile, () => CanOpenFile);
        OpenInPhotosCommand = new RelayCommand(OpenInWindowsPhotos, () => CanOpenFile);
        OpenWithSystemDefaultCommand = new RelayCommand(OpenWithSystemDefault, () => CanOpenFile);
        RevealFileCommand = new RelayCommand(RevealInExplorer, () => CanOpenFile);
        OpenPostCommand = new RelayCommand(OpenPostInBrowser);
    }

    public MediaItem Item { get; }

    public string UniqueKey => Item.UniqueKey;
    public string Title => Item.PostTitle;
    public string SubredditDisplay => $"r/{Item.Subreddit}";
    public string AuthorDisplay => $"u/{Item.Author}";
    public string FileName => Item.SuggestedFileName;
    public MediaKind Kind => Item.Kind;
    public bool IsNsfw => Item.IsNsfw;

    public string KindBadge => Item.Kind switch
    {
        MediaKind.Image => "IMG",
        MediaKind.GalleryImage => Item.GalleryTotal > 1 ? $"GAL {Item.GalleryIndex}/{Item.GalleryTotal}" : "GAL",
        MediaKind.Video => "VID",
        MediaKind.Gif => "GIF",
        _ => "MEDIA"
    };

    public string? Flair => Item.Flair;
    public bool HasFlair => !string.IsNullOrWhiteSpace(Item.Flair);

    public string MetaLine
    {
        get
        {
            var parts = new List<string>
            {
                SubredditDisplay,
                AuthorDisplay,
                Item.FileExtension.TrimStart('.').ToUpperInvariant()
            };

            if (Item.Width is > 0 && Item.Height is > 0)
                parts.Add($"{Item.Width}×{Item.Height}");

            if (Item.Score > 0)
                parts.Add($"▲ {Item.Score:N0}");

            if (Item.IsPartOfMultiItemGallery)
                parts.Add("Gallery Folder");

            return string.Join("  •  ", parts);
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
                _selectionChangedCallback?.Invoke();
        }
    }

    public DownloadStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(CanOpenFile));
                RaiseFileCommandStates();
            }
        }
    }

    public bool IsActive => Status is DownloadStatus.Downloading or DownloadStatus.Muxing;

    public double ProgressPercent
    {
        get => _progressPercent;
        set => SetProperty(ref _progressPercent, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public string? LocalFilePath
    {
        get => _localFilePath;
        set
        {
            if (SetProperty(ref _localFilePath, value))
            {
                OnPropertyChanged(nameof(CanOpenFile));
                RaiseFileCommandStates();
            }
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (SetProperty(ref _errorMessage, value))
                OnPropertyChanged(nameof(TooltipText));
        }
    }

    public string TooltipText =>
        !string.IsNullOrWhiteSpace(ErrorMessage)
            ? $"{Title}\n{FileName}\nError: {ErrorMessage}"
            : !string.IsNullOrWhiteSpace(LocalFilePath)
                ? $"{Title}\nSaved: {LocalFilePath}"
                : $"{Title}\n{FileName}\n{Item.MediaUrl}";

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            if (SetProperty(ref _thumbnail, value))
                OnPropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    public bool CanOpenFile => !string.IsNullOrWhiteSpace(LocalFilePath) && File.Exists(LocalFilePath);

    public RelayCommand OpenFileCommand { get; }
    public RelayCommand OpenInPhotosCommand { get; }
    public RelayCommand OpenWithSystemDefaultCommand { get; }
    public RelayCommand RevealFileCommand { get; }
    public RelayCommand OpenPostCommand { get; }

    public void ApplyProgress(DownloadItemProgress p)
    {
        Status = p.Status;
        ProgressPercent = p.ProgressPercent;
        StatusText = p.StatusText;
        if (!string.IsNullOrWhiteSpace(p.LocalFilePath))
            LocalFilePath = p.LocalFilePath;
        ErrorMessage = p.ErrorMessage;
    }

    public void ResetForRetry()
    {
        Status = DownloadStatus.Queued;
        ProgressPercent = 0;
        StatusText = "Queued";
        ErrorMessage = null;
        IsSelected = true;
    }

    public async Task EnsureThumbnailLoadedAsync(ThumbnailLoader loader, string userAgent)
    {
        if (_thumbnailLoadRequested)
            return;

        // If the local image file is already on disk, decode thumbnail directly offline!
        if (CanOpenFile && !string.IsNullOrWhiteSpace(LocalFilePath))
        {
            var ext = Path.GetExtension(LocalFilePath).ToLowerInvariant();
            if (ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp")
            {
                _thumbnailLoadRequested = true;
                var localBmp = await LoadLocalThumbnailAsync(LocalFilePath);
                if (localBmp is not null)
                {
                    Application.Current?.Dispatcher.InvokeAsync(() => Thumbnail = localBmp);
                    return;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(Item.ThumbnailUrl))
            return;

        _thumbnailLoadRequested = true;
        var img = await loader.LoadAsync(Item.ThumbnailUrl, userAgent);
        if (img is not null)
        {
            Application.Current?.Dispatcher.InvokeAsync(() => Thumbnail = img);
        }
    }

    private static Task<ImageSource?> LoadLocalThumbnailAsync(string path) => Task.Run<ImageSource?>(() =>
    {
        try
        {
            byte[] bytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var copy = new MemoryStream())
            {
                fs.CopyTo(copy);
                bytes = copy.ToArray();
            }
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            using var ms = new MemoryStream(bytes);
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 180;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    });

    public void OpenFile()
    {
        if (!CanOpenFile || string.IsNullOrWhiteSpace(LocalFilePath))
            return;

        WindowsMediaOpener.OpenMediaFile(LocalFilePath, Item.Kind, _preferWindowsPhotos());
    }

    public void OpenInWindowsPhotos()
    {
        if (!CanOpenFile || string.IsNullOrWhiteSpace(LocalFilePath))
            return;

        if (!WindowsMediaOpener.TryOpenInWindowsPhotos(LocalFilePath))
            WindowsMediaOpener.OpenWithSystemDefault(LocalFilePath);
    }

    public void OpenWithSystemDefault()
    {
        if (!CanOpenFile || string.IsNullOrWhiteSpace(LocalFilePath))
            return;

        WindowsMediaOpener.OpenWithSystemDefault(LocalFilePath);
    }

    public void RevealInExplorer()
    {
        if (string.IsNullOrWhiteSpace(LocalFilePath) || !File.Exists(LocalFilePath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{LocalFilePath}\"")
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore explorer error
        }
    }

    public void OpenPostInBrowser()
    {
        if (string.IsNullOrWhiteSpace(Item.PostPermalink))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(Item.PostPermalink) { UseShellExecute = true });
        }
        catch
        {
            // Ignore browser error
        }
    }

    private void RaiseFileCommandStates()
    {
        OpenFileCommand.RaiseCanExecuteChanged();
        OpenInPhotosCommand.RaiseCanExecuteChanged();
        OpenWithSystemDefaultCommand.RaiseCanExecuteChanged();
        RevealFileCommand.RaiseCanExecuteChanged();
    }
}
