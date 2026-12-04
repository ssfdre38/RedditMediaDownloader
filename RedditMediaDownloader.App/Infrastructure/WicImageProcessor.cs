using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.App.Infrastructure;

/// <summary>
/// High-speed native Windows Imaging Component (WIC) image processor:
/// computes 64-bit dHash perceptual hashes in ~1ms with zero external processes,
/// and converts WebP to JPG/PNG with FFmpeg fallback.
/// </summary>
public sealed class WicImageProcessor(Func<string?> ffmpegPathProvider) : IImageProcessor
{
    private readonly FfmpegImageProcessor _ffmpegFallback = new(ffmpegPathProvider);

    public Task<ImageAnalysisResult?> AnalyzeImageAsync(string filePath, CancellationToken ct = default)
    {
        return Task.Run(() => AnalyzeCore(filePath), ct);
    }

    public async Task<string?> ConvertWebpAsync(string sourceWebpPath, WebpConversionMode mode, CancellationToken ct = default)
    {
        if (mode == WebpConversionMode.KeepOriginal || !File.Exists(sourceWebpPath))
            return null;

        var targetExt = mode == WebpConversionMode.ConvertToPng ? ".png" : ".jpg";
        var targetPath = Path.ChangeExtension(sourceWebpPath, targetExt);

        // Try native WIC decode + encode first (fast, in-process)
        var wicResult = await Task.Run(() => TryConvertViaWic(sourceWebpPath, targetPath, mode), ct);
        if (wicResult)
            return targetPath;

        // Fall back to FFmpeg if Windows WebP WIC codec isn't installed
        return await _ffmpegFallback.ConvertWebpAsync(sourceWebpPath, mode, ct);
    }

    private static ImageAnalysisResult? AnalyzeCore(string filePath)
    {
        if (!File.Exists(filePath))
            return null;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return null;

            var frame = decoder.Frames[0];
            var origW = frame.PixelWidth;
            var origH = frame.PixelHeight;
            if (origW <= 0 || origH <= 0)
                return null;

            // Scale to 9x8 and convert to Gray8 for 64-bit dHash
            var scaleX = 9.0 / origW;
            var scaleY = 8.0 / origH;
            var scaled = new TransformedBitmap(frame, new ScaleTransform(scaleX, scaleY));
            var gray = new FormatConvertedBitmap(scaled, PixelFormats.Gray8, null, 0);

            var stride = 9;
            var pixels = new byte[9 * 8];
            var copyW = Math.Min(9, gray.PixelWidth);
            var copyH = Math.Min(8, gray.PixelHeight);
            gray.CopyPixels(new System.Windows.Int32Rect(0, 0, copyW, copyH), pixels, stride, 0);

            var dHash = PerceptualHashHelper.ComputeDHashFrom9x8Gray(pixels);
            return new ImageAnalysisResult(dHash, origW, origH);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryConvertViaWic(string sourceWebpPath, string targetPath, WebpConversionMode mode)
    {
        try
        {
            using var fs = new FileStream(sourceWebpPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return false;

            var frame = decoder.Frames[0];
            BitmapEncoder encoder = mode == WebpConversionMode.ConvertToPng
                ? new PngBitmapEncoder()
                : new JpegBitmapEncoder { QualityLevel = 95 };

            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(outFs);
            return File.Exists(targetPath) && new FileInfo(targetPath).Length > 0;
        }
        catch
        {
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            return false;
        }
    }
}
