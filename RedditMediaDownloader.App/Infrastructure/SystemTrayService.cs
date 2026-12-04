using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RedditMediaDownloader.App.Infrastructure;

/// <summary>
/// Zero-WinForms native Shell_NotifyIconW system tray & Windows toast/balloon notification service.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const int WmTrayCallback = 0x8001;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifInfo = 0x00000001;

    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private HwndSource? _hwndSource;
    private bool _iconAdded;
    private bool _disposed;

    public event Action? RestoreRequested;

    public void Attach(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(window).Handle;
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProc);

            var exePath = Environment.ProcessPath ?? string.Empty;
            if (!string.IsNullOrEmpty(exePath))
            {
                ushort iconIndex = 0;
                _hIcon = ExtractAssociatedIcon(IntPtr.Zero, exePath, ref iconIndex);
            }

            if (_hIcon == IntPtr.Zero)
                _hIcon = LoadIcon(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION
        };
    }

    public void EnsureTrayIconVisible(string tooltip = "Reddit Media Downloader")
    {
        if (_hwnd == IntPtr.Zero || _disposed)
            return;

        var data = CreateBaseData(tooltip);
        if (!_iconAdded)
        {
            _iconAdded = Shell_NotifyIcon(NimAdd, ref data);
        }
        else
        {
            Shell_NotifyIcon(NimModify, ref data);
        }
    }

    public void HideTrayIcon()
    {
        if (!_iconAdded || _hwnd == IntPtr.Zero)
            return;

        var data = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = 1
        };
        Shell_NotifyIcon(NimDelete, ref data);
        _iconAdded = false;
    }

    public void ShowNotification(string title, string message)
    {
        if (_hwnd == IntPtr.Zero || _disposed)
            return;

        EnsureTrayIconVisible("Reddit Media Downloader");

        var data = CreateBaseData("Reddit Media Downloader");
        data.uFlags |= NifInfo;
        data.dwInfoFlags = NiifInfo;
        data.szInfoTitle = Truncate(title, 62);
        data.szInfo = Truncate(message, 250);

        Shell_NotifyIcon(NimModify, ref data);
    }

    private NotifyIconData CreateBaseData(string tooltip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NifMessage | NifIcon | NifTip,
        uCallbackMessage = WmTrayCallback,
        hIcon = _hIcon,
        szTip = Truncate(tooltip, 126)
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmTrayCallback)
        {
            var mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WmLButtonDblClk or WmLButtonUp or WmRButtonUp)
            {
                RestoreRequested?.Invoke();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        HideTrayIcon();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;

        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractAssociatedIcon(IntPtr hInst, string lpIconPath, ref ushort lpiIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
