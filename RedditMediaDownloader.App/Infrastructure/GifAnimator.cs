using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RedditMediaDownloader.App.Infrastructure;

public sealed record AnimatedGifFrame(BitmapSource Image, TimeSpan Delay);

public sealed record DecodedGif(IReadOnlyList<AnimatedGifFrame> Frames, int Width, int Height);

/// <summary>
/// Thread-safe native WIC + BGRA32 animated GIF frame compositor with full canvas disposal & frame-delay support.
/// Runs cleanly on background ThreadPool threads without blocking the WPF UI thread.
/// </summary>
public static class GifAnimator
{
    private const int MaxCompositedFrames = 320;

    public static Task<DecodedGif?> DecodeAsync(byte[] gifBytes, CancellationToken ct = default) =>
        Task.Run(() => DecodeCore(gifBytes, ct), ct);

    public static DecodedGif? DecodeCore(byte[] gifBytes, CancellationToken ct = default)
    {
        if (gifBytes is null || gifBytes.Length < 6)
            return null;

        try
        {
            using var ms = new MemoryStream(gifBytes);
            var decoder = new GifBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return null;

            // Single-frame GIF: fast path
            if (decoder.Frames.Count == 1)
            {
                var f0 = decoder.Frames[0];
                if (f0.CanFreeze) f0.Freeze();
                return new DecodedGif([new AnimatedGifFrame(f0, TimeSpan.FromMilliseconds(100))], f0.PixelWidth, f0.PixelHeight);
            }

            var canvasW = TryGetMetaInt(decoder.Metadata as BitmapMetadata, "/logscrdesc/Width") ?? decoder.Frames[0].PixelWidth;
            var canvasH = TryGetMetaInt(decoder.Metadata as BitmapMetadata, "/logscrdesc/Height") ?? decoder.Frames[0].PixelHeight;
            canvasW = Math.Max(canvasW, decoder.Frames[0].PixelWidth);
            canvasH = Math.Max(canvasH, decoder.Frames[0].PixelHeight);

            if (canvasW <= 0 || canvasH <= 0 || (long)canvasW * canvasH > 16_000_000)
                return null;

            var canvasStride = canvasW * 4;
            var canvas = new byte[canvasStride * canvasH];
            var previousBackup = new byte[canvas.Length];
            var frames = new List<AnimatedGifFrame>(Math.Min(decoder.Frames.Count, MaxCompositedFrames));

            var frameCount = Math.Min(decoder.Frames.Count, MaxCompositedFrames);
            for (var i = 0; i < frameCount; i++)
            {
                ct.ThrowIfCancellationRequested();

                var rawFrame = decoder.Frames[i];
                var meta = rawFrame.Metadata as BitmapMetadata;

                var left = Math.Max(0, TryGetMetaInt(meta, "/imgdesc/Left") ?? 0);
                var top = Math.Max(0, TryGetMetaInt(meta, "/imgdesc/Top") ?? 0);
                var delayCs = TryGetMetaInt(meta, "/grctlext/Delay") ?? 10;
                var disposal = TryGetMetaInt(meta, "/grctlext/Disposal") ?? 0;

                var delayMs = delayCs <= 1 ? 100 : Math.Clamp(delayCs * 10, 20, 5000);

                if (disposal == 3)
                    Buffer.BlockCopy(canvas, 0, previousBackup, 0, canvas.Length);

                // Convert raw frame to Bgra32 and alpha-composite onto canvas
                var bgraFrame = rawFrame.Format == PixelFormats.Bgra32
                    ? (BitmapSource)rawFrame
                    : new FormatConvertedBitmap(rawFrame, PixelFormats.Bgra32, null, 0);

                var fw = bgraFrame.PixelWidth;
                var fh = bgraFrame.PixelHeight;
                var fStride = fw * 4;
                var fPixels = new byte[fStride * fh];
                bgraFrame.CopyPixels(fPixels, fStride, 0);

                var copyW = Math.Min(fw, canvasW - left);
                var copyH = Math.Min(fh, canvasH - top);
                for (var y = 0; y < copyH; y++)
                {
                    var srcRow = y * fStride;
                    var dstRow = (top + y) * canvasStride + left * 4;
                    for (var x = 0; x < copyW; x++)
                    {
                        var sp = srcRow + x * 4;
                        var alpha = fPixels[sp + 3];
                        if (alpha == 0)
                            continue;

                        var dp = dstRow + x * 4;
                        if (alpha == 255)
                        {
                            canvas[dp] = fPixels[sp];
                            canvas[dp + 1] = fPixels[sp + 1];
                            canvas[dp + 2] = fPixels[sp + 2];
                            canvas[dp + 3] = 255;
                        }
                        else
                        {
                            var inv = 255 - alpha;
                            canvas[dp] = (byte)((fPixels[sp] * alpha + canvas[dp] * inv) / 255);
                            canvas[dp + 1] = (byte)((fPixels[sp + 1] * alpha + canvas[dp + 1] * inv) / 255);
                            canvas[dp + 2] = (byte)((fPixels[sp + 2] * alpha + canvas[dp + 2] * inv) / 255);
                            canvas[dp + 3] = (byte)Math.Min(255, alpha + (canvas[dp + 3] * inv) / 255);
                        }
                    }
                }

                var frozenFrame = BitmapSource.Create(
                    canvasW, canvasH, 96, 96, PixelFormats.Bgra32, null, canvas, canvasStride);
                frozenFrame.Freeze();
                frames.Add(new AnimatedGifFrame(frozenFrame, TimeSpan.FromMilliseconds(delayMs)));

                // Apply disposal method for next frame
                if (disposal == 2)
                {
                    for (var y = 0; y < copyH; y++)
                    {
                        Array.Clear(canvas, (top + y) * canvasStride + left * 4, copyW * 4);
                    }
                }
                else if (disposal == 3)
                {
                    Buffer.BlockCopy(previousBackup, 0, canvas, 0, canvas.Length);
                }
            }

            return frames.Count > 0 ? new DecodedGif(frames, canvasW, canvasH) : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static int? TryGetMetaInt(BitmapMetadata? meta, string query)
    {
        if (meta is null) return null;
        try
        {
            if (meta.ContainsQuery(query))
            {
                var val = meta.GetQuery(query);
                if (val is not null)
                    return Convert.ToInt32(val);
            }
        }
        catch { }
        return null;
    }
}
