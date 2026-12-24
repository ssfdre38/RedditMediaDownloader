using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.App.Infrastructure;

public sealed record DecodedStaticImage(BitmapSource Image, ushort ExifOrientation);

/// <summary>
/// Thread-safe WIC static image decoder that automatically respects EXIF orientation tags (1..8)
/// and supports all Windows WIC codecs (JPEG, PNG, WebP, BMP, TIFF, HEIC, AVIF, JFIF).
/// </summary>
public static class ExifImageDecoder
{
    public static DecodedStaticImage? Decode(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return null;

        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(
                ms,
                BitmapCreateOptions.None,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
                return null;

            var frame = decoder.Frames[0];
            var orientation = ReadExifOrientation(frame.Metadata as BitmapMetadata);
            var transformInfo = ViewerViewportMath.ResolveExifTransform(orientation);

            BitmapSource result = frame;
            if (!transformInfo.IsIdentity)
            {
                var group = new TransformGroup();
                if (transformInfo.FlipHorizontal || transformInfo.FlipVertical)
                {
                    group.Children.Add(new ScaleTransform(
                        transformInfo.FlipHorizontal ? -1.0 : 1.0,
                        transformInfo.FlipVertical ? -1.0 : 1.0));
                }

                if (transformInfo.RotationDegrees != 0)
                    group.Children.Add(new RotateTransform(transformInfo.RotationDegrees));

                var transformed = new TransformedBitmap(frame, group);
                // Materialize into CachedBitmap so GPU rendering doesn't re-run transform on every frame
                result = new CachedBitmap(transformed, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            }

            if (result.CanFreeze)
                result.Freeze();

            return new DecodedStaticImage(result, orientation);
        }
        catch
        {
            // Fallback to plain BitmapImage in case a specialized WIC codec dislikes BitmapDecoder
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                return new DecodedStaticImage(bmp, 1);
            }
            catch
            {
                return null;
            }
        }
    }

    private static ushort ReadExifOrientation(BitmapMetadata? meta)
    {
        if (meta is null)
            return 1;

        string[] queries =
        [
            "/app1/ifd/{ushort=274}",
            "/ifd/{ushort=274}",
            "System.Photo.Orientation"
        ];

        foreach (var query in queries)
        {
            try
            {
                if (meta.ContainsQuery(query))
                {
                    var val = meta.GetQuery(query);
                    if (val is not null)
                    {
                        var num = Convert.ToUInt16(val);
                        if (num is >= 1 and <= 8)
                            return num;
                    }
                }
            }
            catch
            {
                // Format doesn't support this metadata query path
            }
        }

        return 1;
    }
}

/// <summary>
/// Safely deletes files, preferring the Windows Recycle Bin on local fixed drives
/// while clearly distinguishing network/SMB shares (which lack a Windows Recycle Bin).
/// </summary>
public static class RecycleBinHelper
{
    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct fileOp);

    public static bool SupportsRecycleBin(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return false;

            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root))
                return false;

            var drive = new DriveInfo(root);
            return drive.DriveType == DriveType.Fixed;
        }
        catch
        {
            return false;
        }
    }

    public static bool DeleteFile(string path, bool allowRecycleBin, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path))
            return true;

        try
        {
            if (!File.Exists(path))
                return true;

            if (allowRecycleBin && SupportsRecycleBin(path))
            {
                var op = new ShFileOpStruct
                {
                    wFunc = FoDelete,
                    pFrom = Path.GetFullPath(path) + "\0\0",
                    fFlags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi
                };

                var rc = SHFileOperation(ref op);
                if (rc == 0 && !op.fAnyOperationsAborted && !File.Exists(path))
                    return true;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
