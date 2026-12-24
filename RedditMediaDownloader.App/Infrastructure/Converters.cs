using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.App.Infrastructure;

public static partial class WindowChromeHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void EnableDarkTitleBar(Window window, bool clampToPrimaryWorkArea = true)
    {
        if (window.WindowStartupLocation != WindowStartupLocation.CenterOwner)
        {
            if (clampToPrimaryWorkArea)
                ClampToWorkArea(window);
            else
                ClampToVirtualScreen(window);
        }

        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    var useDark = 1;
                    _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
                }
            }
            catch
            {
                // Non-critical visual enhancement on older Windows builds
            }
        };

        window.Loaded += (_, _) =>
        {
            if (clampToPrimaryWorkArea)
                ClampToWorkArea(window);
            else
                ClampToVirtualScreen(window);
        };
    }

    public static void ClampToVirtualScreen(Window window)
    {
        if (window.WindowState == WindowState.Maximized)
            return;

        var vLeft = SystemParameters.VirtualScreenLeft;
        var vTop = SystemParameters.VirtualScreenTop;
        var vWidth = SystemParameters.VirtualScreenWidth;
        var vHeight = SystemParameters.VirtualScreenHeight;
        if (vWidth <= 0 || vHeight <= 0)
            return;

        var actualW = double.IsNaN(window.Width) ? window.ActualWidth : window.Width;
        var actualH = double.IsNaN(window.Height) ? window.ActualHeight : window.Height;
        if (actualW <= 0 || actualH <= 0)
            return;

        // Only pull back if the window title bar would be completely unreachable off-screen
        var vRight = vLeft + vWidth;
        var vBottom = vTop + vHeight;
        var left = double.IsNaN(window.Left) ? SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - actualW) / 2.0 : window.Left;
        var top = double.IsNaN(window.Top) ? SystemParameters.WorkArea.Top + (SystemParameters.WorkArea.Height - actualH) / 2.0 : window.Top;

        if (left + 80 > vRight || left + actualW - 80 < vLeft || top < vTop - 10 || top + 60 > vBottom)
        {
            ClampToWorkArea(window);
        }
    }

    public static void ClampToWorkArea(Window window)
    {
        if (window.WindowState == WindowState.Maximized)
            return;

        var work = SystemParameters.WorkArea;
        if (work.Width <= 0 || work.Height <= 0)
            return;

        var maxW = Math.Max(420, work.Width - 28);
        var maxH = Math.Max(340, work.Height - 28);

        if (window.MinWidth > maxW) window.MinWidth = maxW;
        if (window.MinHeight > maxH) window.MinHeight = maxH;

        if (!double.IsNaN(window.Width) && window.Width > maxW)
            window.Width = maxW;
        if (!double.IsNaN(window.Height) && window.Height > maxH)
            window.Height = maxH;

        var actualW = double.IsNaN(window.Width) ? window.ActualWidth : window.Width;
        var actualH = double.IsNaN(window.Height) ? window.ActualHeight : window.Height;

        if (actualW > 0 && actualH > 0)
        {
            var left = double.IsNaN(window.Left) ? work.Left + (work.Width - actualW) / 2.0 : window.Left;
            var top = double.IsNaN(window.Top) ? work.Top + (work.Height - actualH) / 2.0 : window.Top;

            var maxLeft = work.Right - actualW;
            var maxTop = work.Bottom - actualH;

            window.Left = Math.Clamp(left, work.Left + 4, Math.Max(work.Left + 4, maxLeft));
            window.Top = Math.Clamp(top, work.Top + 4, Math.Max(work.Top + 4, maxTop));
        }
    }
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : false;
}

public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is null || parameter is null)
            return false;

        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is true && parameter is not null)
        {
            return Enum.Parse(targetType, parameter.ToString()!, ignoreCase: true);
        }
        return Binding.DoNothing;
    }
}

public sealed class EnumEqualsToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is null || parameter is null)
            return Visibility.Collapsed;

        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class StatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush QueuedBrush = Create("#334155");
    private static readonly SolidColorBrush ActiveBrush = Create("#2563EB");
    private static readonly SolidColorBrush MuxingBrush = Create("#7C3AED");
    private static readonly SolidColorBrush DoneBrush = Create("#059669");
    private static readonly SolidColorBrush SkippedBrush = Create("#B45309");
    private static readonly SolidColorBrush FailedBrush = Create("#DC2626");
    private static readonly SolidColorBrush CancelledBrush = Create("#475569");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is DownloadStatus status
            ? status switch
            {
                DownloadStatus.Queued => QueuedBrush,
                DownloadStatus.Downloading => ActiveBrush,
                DownloadStatus.Muxing => MuxingBrush,
                DownloadStatus.Completed => DoneBrush,
                DownloadStatus.Skipped => SkippedBrush,
                DownloadStatus.Failed => FailedBrush,
                DownloadStatus.Cancelled => CancelledBrush,
                _ => QueuedBrush
            }
            : QueuedBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Create(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class MediaKindToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ImageBrush = Create("#0284C7");
    private static readonly SolidColorBrush GalleryBrush = Create("#7C3AED");
    private static readonly SolidColorBrush VideoBrush = Create("#EA580C");
    private static readonly SolidColorBrush GifBrush = Create("#0D9488");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is MediaKind kind
            ? kind switch
            {
                MediaKind.Image => ImageBrush,
                MediaKind.GalleryImage => GalleryBrush,
                MediaKind.Video => VideoBrush,
                MediaKind.Gif => GifBrush,
                _ => ImageBrush
            }
            : ImageBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Create(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
