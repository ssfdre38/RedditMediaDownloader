using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.App.Infrastructure;

public sealed class ClipboardWatcher : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _isListening;
    private string _lastCaptured = string.Empty;

    public event Action<IReadOnlyList<string>>? SupportedUrlsCopied;

    public bool IsEnabled { get; private set; }

    public void Attach(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(window).Handle;
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProc);
            if (IsEnabled)
                StartListening();
        };
    }

    public void SetEnabled(bool enabled)
    {
        IsEnabled = enabled;
        if (_hwnd == IntPtr.Zero)
            return;

        if (enabled)
            StartListening();
        else
            StopListening();
    }

    private void StartListening()
    {
        if (_isListening || _hwnd == IntPtr.Zero)
            return;

        _isListening = AddClipboardFormatListener(_hwnd);
    }

    private void StopListening()
    {
        if (!_isListening || _hwnd == IntPtr.Zero)
            return;

        RemoveClipboardFormatListener(_hwnd);
        _isListening = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && IsEnabled)
        {
            HandleClipboardUpdate();
        }
        return IntPtr.Zero;
    }

    private void HandleClipboardUpdate()
    {
        try
        {
            if (!Clipboard.ContainsText())
                return;

            var text = Clipboard.GetText()?.Trim();
            if (string.IsNullOrWhiteSpace(text) || string.Equals(text, _lastCaptured, StringComparison.Ordinal))
                return;

            var tokens = RedditUrlParser.SplitBatchInput(text);
            var matched = new List<string>();
            foreach (var token in tokens)
            {
                var parsed = RedditUrlParser.Parse(token);
                if (parsed.Kind != ParsedTargetKind.Unknown)
                    matched.Add(token);
            }

            if (matched.Count > 0)
            {
                _lastCaptured = text;
                SupportedUrlsCopied?.Invoke(matched);
            }
        }
        catch
        {
            // Clipboard can briefly be locked by another application
        }
    }

    public void Dispose()
    {
        StopListening();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
