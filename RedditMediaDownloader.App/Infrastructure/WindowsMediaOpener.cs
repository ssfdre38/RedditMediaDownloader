using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.App.Infrastructure;

public static class WindowsMediaOpener
{
    public const string WindowsPhotosAumid = "Microsoft.Windows.Photos_8wekyb3d8bbwe!App";

    private static readonly ConcurrentDictionary<string, string?> ProgIdCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ImageAndGifExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".tif", ".tiff", ".heic", ".heif", ".ico"
    };

    private const uint SeeMaskClassName = 0x00000001;
    private const uint SeeMaskFlagNoUi = 0x00000400;
    private const int SwShowNormal = 1;

    public static bool ShouldUseWindowsPhotos(string filePath, MediaKind kind)
    {
        if (kind is MediaKind.Image or MediaKind.GalleryImage or MediaKind.Gif)
            return true;

        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && ImageAndGifExtensions.Contains(ext);
    }

    public static void OpenMediaFile(string filePath, MediaKind kind, bool preferWindowsPhotosForImagesAndGifs)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        if (preferWindowsPhotosForImagesAndGifs && ShouldUseWindowsPhotos(filePath, kind))
        {
            if (TryOpenInWindowsPhotos(filePath))
                return;
        }

        OpenWithSystemDefault(filePath);
    }

    public static bool TryOpenInWindowsPhotos(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        var fullPath = Path.GetFullPath(filePath);
        var ext = Path.GetExtension(fullPath);
        var progId = FindWindowsPhotosProgId(ext);
        if (string.IsNullOrWhiteSpace(progId))
            return false;

        try
        {
            var sei = new ShellExecuteInfo
            {
                cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
                fMask = SeeMaskClassName | SeeMaskFlagNoUi,
                lpVerb = "open",
                lpFile = fullPath,
                lpClass = progId,
                nShow = SwShowNormal
            };

            return ShellExecuteEx(ref sei);
        }
        catch
        {
            return false;
        }
    }

    public static void OpenWithSystemDefault(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch errors
        }
    }

    private static string? FindWindowsPhotosProgId(string? extension)
    {
        var cacheKey = string.IsNullOrWhiteSpace(extension)
            ? "*"
            : extension.StartsWith('.') ? extension : "." + extension;

        return ProgIdCache.GetOrAdd(cacheKey, ResolveWindowsPhotosProgIdUncached);
    }

    private static string? ResolveWindowsPhotosProgIdUncached(string extKey)
    {
        // 1. Prefer the exact ProgId registered under OpenWithProgids for this file extension
        if (extKey != "*")
        {
            var fromHkcu = FindPhotosProgIdInOpenWith(Registry.CurrentUser, $@"Software\Classes\{extKey}\OpenWithProgids");
            if (!string.IsNullOrWhiteSpace(fromHkcu))
                return fromHkcu;

            var fromHkcr = FindPhotosProgIdInOpenWith(Registry.ClassesRoot, $@"{extKey}\OpenWithProgids");
            if (!string.IsNullOrWhiteSpace(fromHkcr))
                return fromHkcr;
        }

        // 2. Fallback: locate any Windows Photos AppX ProgId with a Shell\open verb
        try
        {
            using var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes");
            if (classes is null)
                return null;

            foreach (var name in classes.GetSubKeyNames())
            {
                if (!name.StartsWith("AppX", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (IsWindowsPhotosProgId(name))
                    return name;
            }
        }
        catch
        {
            // Ignore registry read issues
        }

        return null;
    }

    private static string? FindPhotosProgIdInOpenWith(RegistryKey root, string subKeyPath)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath);
            if (key is null)
                return null;

            foreach (var progId in key.GetValueNames())
            {
                if (!string.IsNullOrWhiteSpace(progId) && IsWindowsPhotosProgId(progId))
                    return progId;
            }
        }
        catch
        {
            // Ignore registry read issues
        }

        return null;
    }

    private static bool IsWindowsPhotosProgId(string progId)
    {
        try
        {
            using var appKey = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{progId}\Application")
                               ?? Registry.ClassesRoot.OpenSubKey($@"{progId}\Application");
            var aumid = appKey?.GetValue("AppUserModelID") as string;
            if (!string.Equals(aumid, WindowsPhotosAumid, StringComparison.OrdinalIgnoreCase))
                return false;

            using var openKey = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{progId}\Shell\open")
                                ?? Registry.ClassesRoot.OpenSubKey($@"{progId}\Shell\open");
            return openKey is not null;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo lpExecInfo);
}
