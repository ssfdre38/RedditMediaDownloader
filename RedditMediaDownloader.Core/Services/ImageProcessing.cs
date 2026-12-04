using System.Numerics;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.Core.Services;

public sealed record ImageAnalysisResult(ulong? PerceptualHash, int Width, int Height);

/// <summary>
/// Pluggable image analysis & conversion service (implemented via native Windows WIC in the WPF app,
/// with an FFmpeg/stream fallback available in Core).
/// </summary>
public interface IImageProcessor
{
    Task<ImageAnalysisResult?> AnalyzeImageAsync(string filePath, CancellationToken ct = default);
    Task<string?> ConvertWebpAsync(string sourceWebpPath, WebpConversionMode mode, CancellationToken ct = default);
}

public static class PerceptualHashHelper
{
    public const int DefaultHammingThreshold = 4;

    /// <summary>
    /// Computes a 64-bit Difference Hash (dHash) from a 9x8 grayscale luminance buffer (72 bytes).
    /// Adjacent horizontal pixels are compared (8 comparisons x 8 rows = 64 bits).
    /// </summary>
    public static ulong ComputeDHashFrom9x8Gray(ReadOnlySpan<byte> gray9x8)
    {
        if (gray9x8.Length < 72)
            throw new ArgumentException("Expected at least 72 luminance bytes (9x8).", nameof(gray9x8));

        ulong hash = 0;
        var bit = 0;
        for (var y = 0; y < 8; y++)
        {
            var rowOffset = y * 9;
            for (var x = 0; x < 8; x++)
            {
                if (gray9x8[rowOffset + x] < gray9x8[rowOffset + x + 1])
                    hash |= 1UL << bit;
                bit++;
            }
        }

        return hash;
    }

    public static int HammingDistance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    public static bool IsNearDuplicate(ulong a, ulong b, int maxDistance = DefaultHammingThreshold) =>
        HammingDistance(a, b) <= maxDistance;
}

public sealed class FfmpegImageProcessor(Func<string?> ffmpegPathProvider) : IImageProcessor
{
    public Task<ImageAnalysisResult?> AnalyzeImageAsync(string filePath, CancellationToken ct = default)
    {
        // Fast pure-managed analysis isn't required in Core fallback when WIC is available in App.
        return Task.FromResult<ImageAnalysisResult?>(null);
    }

    public async Task<string?> ConvertWebpAsync(string sourceWebpPath, WebpConversionMode mode, CancellationToken ct = default)
    {
        if (mode == WebpConversionMode.KeepOriginal || !File.Exists(sourceWebpPath))
            return null;

        var ffmpegPath = FfmpegMuxer.ResolveFfmpegPath(ffmpegPathProvider());
        if (string.IsNullOrWhiteSpace(ffmpegPath))
            return null;

        var targetExt = mode == WebpConversionMode.ConvertToPng ? ".png" : ".jpg";
        var targetPath = Path.ChangeExtension(sourceWebpPath, targetExt);

        var ok = await FfmpegMuxer.ConvertImageAsync(ffmpegPath, sourceWebpPath, targetPath, ct);
        return ok && File.Exists(targetPath) ? targetPath : null;
    }
}
