using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.Web;

/// <summary>
/// Cross-platform IImageProcessor backed by FFmpeg (works on Linux, macOS, and Windows headless servers without WPF/WIC).
/// </summary>
public sealed class CrossPlatformImageProcessor(Func<string?> ffmpegPathProvider) : IImageProcessor
{
    public async Task<ImageAnalysisResult?> AnalyzeImageAsync(string filePath, CancellationToken ct = default)
    {
        var ffmpeg = FfmpegMuxer.ResolveFfmpegPath(ffmpegPathProvider());
        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(filePath))
            return null;

        try
        {
            // Ask FFmpeg to decode and emit raw 9x8 8-bit grayscale bytes to stdout for exact 64-bit dHash!
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(filePath);
            psi.ArgumentList.Add("-vframes");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("scale=9:8:flags=bilinear,format=gray");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("rawvideo");
            psi.ArgumentList.Add("pipe:1");

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;

            using var ms = new MemoryStream(72);
            var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            await copyTask.WaitAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            _ = await errTask;

            var gray = ms.ToArray();
            if (proc.ExitCode != 0 || gray.Length < 72)
                return null;

            var dHash = PerceptualHashHelper.ComputeDHashFrom9x8Gray(gray);
            return new ImageAnalysisResult(dHash, 0, 0);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> ConvertWebpAsync(string sourceWebpPath, WebpConversionMode mode, CancellationToken ct = default)
    {
        if (mode == WebpConversionMode.KeepOriginal || !File.Exists(sourceWebpPath))
            return null;

        var ffmpeg = FfmpegMuxer.ResolveFfmpegPath(ffmpegPathProvider());
        if (string.IsNullOrWhiteSpace(ffmpeg))
            return null;

        var targetExt = mode == WebpConversionMode.ConvertToPng ? ".png" : ".jpg";
        var targetPath = Path.ChangeExtension(sourceWebpPath, targetExt);
        var ok = await FfmpegMuxer.ConvertImageAsync(ffmpeg, sourceWebpPath, targetPath, ct);
        return ok ? targetPath : null;
    }
}

/// <summary>
/// Bounded disk thumbnail cache for fast mobile/LAN browsing over large NAS libraries.
/// Uses FFmpeg when available to scale large images & extract video posters to tiny JPEGs.
/// </summary>
public sealed class WebThumbnailCache : IDisposable
{
    private readonly string _cacheDir;
    private readonly Func<string?> _ffmpegPathProvider;
    private readonly SemaphoreSlim _gate = new(3, 3);

    public WebThumbnailCache(Func<string?> ffmpegPathProvider)
    {
        _ffmpegPathProvider = ffmpegPathProvider;
        _cacheDir = Path.Combine(Path.GetTempPath(), "RedditMediaDownloader", "webthumbs");
        try { Directory.CreateDirectory(_cacheDir); } catch { }
    }

    public async Task<(string FilePath, string ContentType)?> GetOrCreateThumbnailAsync(string sourcePath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return null;

        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        var isVideo = ViewerViewportMath.IsSupportedLocalVideoExtension(ext);

        // Small static images (< 220 KB) can be served directly without spawning FFmpeg
        try
        {
            var fi = new FileInfo(sourcePath);
            if (!isVideo && ext != ".gif" && fi.Length <= 220 * 1024)
                return (sourcePath, GetMimeType(ext));

            var hashInput = $"{sourcePath}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput)))[..24].ToLowerInvariant();
            var thumbPath = Path.Combine(_cacheDir, $"{hash}.jpg");

            if (File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 0)
                return (thumbPath, "image/jpeg");

            var ffmpeg = FfmpegMuxer.ResolveFfmpegPath(_ffmpegPathProvider());
            if (string.IsNullOrWhiteSpace(ffmpeg))
                return isVideo ? null : (sourcePath, GetMimeType(ext));

            await _gate.WaitAsync(ct);
            try
            {
                if (File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 0)
                    return (thumbPath, "image/jpeg");

                Directory.CreateDirectory(_cacheDir);
                var tmpPath = $"{thumbPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp.jpg";

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    UseShellExecute = false,
                    RedirectStandardOutput = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-loglevel");
                psi.ArgumentList.Add("error");
                if (isVideo)
                {
                    psi.ArgumentList.Add("-ss");
                    psi.ArgumentList.Add("0.5");
                }
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(sourcePath);
                psi.ArgumentList.Add("-vframes");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-vf");
                psi.ArgumentList.Add("scale='min(420,iw)':-2:force_original_aspect_ratio=decrease");
                psi.ArgumentList.Add("-q:v");
                psi.ArgumentList.Add("6");
                psi.ArgumentList.Add(tmpPath);

                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var errTask = proc.StandardError.ReadToEndAsync(ct);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    try
                    {
                        await proc.WaitForExitAsync(timeout.Token);
                        _ = await errTask;
                    }
                    catch
                    {
                        try { if (!proc.HasExited) proc.Kill(true); } catch { }
                    }

                    if (proc.ExitCode == 0 && File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 0)
                    {
                        try
                        {
                            File.Move(tmpPath, thumbPath, overwrite: true);
                            return (thumbPath, "image/jpeg");
                        }
                        catch { }
                    }
                }

                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
            finally
            {
                _gate.Release();
            }

            return isVideo ? null : (sourcePath, GetMimeType(ext));
        }
        catch
        {
            return isVideo ? null : (sourcePath, GetMimeType(ext));
        }
    }

    public static string GetMimeType(string? extension) => (extension ?? string.Empty).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".jfif" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".avif" => "image/avif",
        ".heic" or ".heif" => "image/heic",
        ".tif" or ".tiff" => "image/tiff",
        ".ico" => "image/x-icon",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".mkv" => "video/x-matroska",
        _ => "application/octet-stream"
    };

    public void Dispose()
    {
        _gate.Dispose();
    }
}
