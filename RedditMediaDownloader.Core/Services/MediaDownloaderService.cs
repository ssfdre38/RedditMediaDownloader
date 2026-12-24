using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.Core.Services;

public sealed class MediaDownloaderService : IDisposable
{
    private static readonly string[] LegacyAudioCandidates =
    [
        "DASH_AUDIO_128.mp4",
        "DASH_AUDIO_64.mp4",
        "DASH_audio.mp4",
        "CMAF_AUDIO_128.mp4",
        "CMAF_AUDIO_64.mp4",
        "audio"
    ];

    private const int DestLockStripeCount = 64;
    private readonly HttpClient _http;
    private readonly DownloadHistoryStore _history;
    private readonly IImageProcessor? _imageProcessor;
    private readonly SemaphoreSlim[] _destLockStripes = CreateLockStripes();

    private static SemaphoreSlim[] CreateLockStripes()
    {
        var stripes = new SemaphoreSlim[DestLockStripeCount];
        for (var i = 0; i < DestLockStripeCount; i++)
            stripes[i] = new SemaphoreSlim(1, 1);
        return stripes;
    }

    public static int SweepStaleStagingFiles(TimeSpan? maxAge = null)
    {
        var stageDir = Path.Combine(Path.GetTempPath(), "RedditMediaDownloader", "stage");
        if (!Directory.Exists(stageDir))
            return 0;

        var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromHours(24));
        var deleted = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(stageDir))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                        deleted++;
                    }
                }
                catch { }
            }
        }
        catch { }
        return deleted;
    }

    public MediaDownloaderService(DownloadHistoryStore history, IImageProcessor? imageProcessor = null)
    {
        _history = history;
        _imageProcessor = imageProcessor;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 16
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    public async Task DownloadBatchAsync(
        IReadOnlyList<MediaItem> items,
        AppSettings settings,
        IProgress<DownloadItemProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        PauseToken pauseToken = default,
        BandwidthThrottler? throttler = null,
        IProgress<TransferTelemetry>? telemetry = null)
    {
        if (items.Count == 0)
            return;

        var ffmpegPath = FfmpegMuxer.ResolveFfmpegPath(settings.FfmpegPath);
        var maxParallel = Math.Clamp(settings.MaxConcurrency, 1, 8);
        var speedTracker = new TransferSpeedTracker();
        var activeWorkers = 0;
        var completedCounter = 0;

        throttler ??= new BandwidthThrottler(settings.MaxBandwidthKBps);

        using var telemetryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var telemetryTask = RunTelemetryLoopAsync(
            telemetry, speedTracker, () => Volatile.Read(ref activeWorkers),
            () => Volatile.Read(ref completedCounter), () => items.Count, telemetryCts.Token);

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxParallel,
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(items, options, async (item, token) =>
            {
                await pauseToken.WaitWhilePausedAsync(token);
                Interlocked.Increment(ref activeWorkers);
                try
                {
                    await DownloadSingleWithRetryAsync(item, settings, ffmpegPath, progress, log, pauseToken, throttler, speedTracker, token);
                }
                finally
                {
                    Interlocked.Decrement(ref activeWorkers);
                    if (Interlocked.Increment(ref completedCounter) % 25 == 0)
                        TrySaveHistorySafe(TimeSpan.FromSeconds(5), log);
                }
            });
        }
        finally
        {
            telemetryCts.Cancel();
            try { await telemetryTask; } catch { /* ignore */ }
            TrySaveHistorySafe(TimeSpan.Zero, log);
        }
    }

    public async Task DownloadStreamAsync(
        ChannelReader<MediaItem> reader,
        AppSettings settings,
        IProgress<DownloadItemProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        PauseToken pauseToken = default,
        BandwidthThrottler? throttler = null,
        IProgress<TransferTelemetry>? telemetry = null,
        Func<int>? totalKnownItemsProvider = null)
    {
        var ffmpegPath = FfmpegMuxer.ResolveFfmpegPath(settings.FfmpegPath);
        var maxParallel = Math.Clamp(settings.MaxConcurrency, 1, 8);
        var speedTracker = new TransferSpeedTracker();
        var activeWorkers = 0;
        var completedCounter = 0;

        throttler ??= new BandwidthThrottler(settings.MaxBandwidthKBps);

        using var telemetryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var telemetryTask = RunTelemetryLoopAsync(
            telemetry, speedTracker, () => Volatile.Read(ref activeWorkers),
            () => Volatile.Read(ref completedCounter), totalKnownItemsProvider, telemetryCts.Token);

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxParallel,
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(reader.ReadAllAsync(ct), options, async (item, token) =>
            {
                await pauseToken.WaitWhilePausedAsync(token);
                Interlocked.Increment(ref activeWorkers);
                try
                {
                    await DownloadSingleWithRetryAsync(item, settings, ffmpegPath, progress, log, pauseToken, throttler, speedTracker, token);
                }
                finally
                {
                    Interlocked.Decrement(ref activeWorkers);
                    if (Interlocked.Increment(ref completedCounter) % 25 == 0)
                        TrySaveHistorySafe(TimeSpan.FromSeconds(5), log);
                }
            });
        }
        finally
        {
            telemetryCts.Cancel();
            try { await telemetryTask; } catch { /* ignore */ }
            TrySaveHistorySafe(TimeSpan.Zero, log);
        }
    }

    private static async Task RunTelemetryLoopAsync(
        IProgress<TransferTelemetry>? telemetry,
        TransferSpeedTracker tracker,
        Func<int> activeWorkersProvider,
        Func<int> completedProvider,
        Func<int>? totalProvider,
        CancellationToken ct)
    {
        if (telemetry is null)
            return;

        var startTicks = Environment.TickCount64;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(450, ct);
                var bps = tracker.GetBytesPerSecond();
                var completed = completedProvider();
                var total = totalProvider?.Invoke() ?? 0;

                TimeSpan? eta = null;
                if (completed >= 2 && total > completed)
                {
                    var elapsedSec = Math.Max(1.0, (Environment.TickCount64 - startTicks) / 1000.0);
                    var itemsPerSec = completed / elapsedSec;
                    if (itemsPerSec > 0.01)
                        eta = TimeSpan.FromSeconds((total - completed) / itemsPerSec);
                }

                telemetry.Report(new TransferTelemetry(bps, tracker.TotalBytes, activeWorkersProvider(), eta));
            }
        }
        catch (OperationCanceledException)
        {
            // Normal exit
        }
    }

    private async Task DownloadSingleWithRetryAsync(
        MediaItem item,
        AppSettings settings,
        string? ffmpegPath,
        IProgress<DownloadItemProgress>? progress,
        Action<string>? log,
        PauseToken pauseToken,
        BandwidthThrottler throttler,
        TransferSpeedTracker speedTracker,
        CancellationToken ct)
    {
        var destPath = FileNameHelper.BuildDestinationPath(settings, item);
        var preserveInOwnGalleryFolder = item.IsPartOfMultiItemGallery && settings.PutGalleriesInOwnFolder;

        // Skip checks (file exists or already recorded in history)
        if (settings.SkipExisting)
        {
            if (File.Exists(destPath) && new FileInfo(destPath).Length > 0)
            {
                var size = new FileInfo(destPath).Length;
                progress?.Report(new DownloadItemProgress(
                    item.UniqueKey, DownloadStatus.Skipped, 100, size, size, "Already exists", destPath));
                return;
            }

            if (settings.UseHistoryTracking && _history.Contains(item.UniqueKey))
            {
                var prevPath = _history.TryGetSavedPath(item.UniqueKey);
                // When PutGalleriesInOwnFolder is enabled, only skip via history if the file was actually
                // saved inside this gallery's own folder and still exists on disk; otherwise download it into the gallery!
                var canSkipViaHistory = !preserveInOwnGalleryFolder ||
                    (!string.IsNullOrWhiteSpace(prevPath) &&
                     IsSameParentDirectory(prevPath, destPath) &&
                     File.Exists(prevPath) &&
                     new FileInfo(prevPath).Length > 0);

                if (canSkipViaHistory)
                {
                    progress?.Report(new DownloadItemProgress(
                        item.UniqueKey, DownloadStatus.Skipped, 100, 0, null,
                        "In download history", prevPath ?? destPath));
                    return;
                }
            }
        }

        // Do NOT create the destination (or gallery) directory yet — stage temp files locally first
        // and only create the destination folder inside CommitFileToDestinationAsync once a file is ready to save.
        var usedAsciiFallback = false;
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await pauseToken.WaitWhilePausedAsync(ct);
                ct.ThrowIfCancellationRequested();

                var isRedditDashVideo =
                    (item.Kind is MediaKind.Video or MediaKind.Gif) &&
                    (!string.IsNullOrWhiteSpace(item.DashManifestUrl) ||
                     item.MediaUrl.Contains("v.redd.it", StringComparison.OrdinalIgnoreCase));

                if (isRedditDashVideo)
                {
                    await DownloadRedditVideoAsync(item, destPath, settings, ffmpegPath, progress, log, pauseToken, throttler, speedTracker, ct);
                }
                else
                {
                    await DownloadDirectMediaAsync(item, destPath, settings, ffmpegPath, progress, log, pauseToken, throttler, speedTracker, ct);
                }

                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                progress?.Report(new DownloadItemProgress(
                    item.UniqueKey, DownloadStatus.Cancelled, 0, 0, null, "Cancelled"));
                throw;
            }
            catch (Exception ex) when (!usedAsciiFallback && IsInvalidFileNameError(ex))
            {
                usedAsciiFallback = true;
                var prevDir = Path.GetDirectoryName(destPath);
                TryDeleteEmptyDirectory(prevDir);
                destPath = FileNameHelper.BuildAsciiFallbackDestinationPath(destPath, item, settings);
                log?.Invoke($"Retrying {item.PostId} with ASCII-safe filename '{Path.GetFileName(destPath)}' (filesystem rejected Unicode name: {ex.Message})");
                attempt = 0; // Give the ASCII fallback full normal retry attempts
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransient(ex))
            {
                var delaySec = ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                    ? attempt * 4
                    : attempt * 2;
                log?.Invoke($"Retry {attempt}/{maxAttempts - 1} for {item.SuggestedFileName} in {delaySec}s: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(delaySec), ct);
            }
            catch (Exception ex)
            {
                log?.Invoke($"Failed {item.SuggestedFileName}: {ex.Message}");
                progress?.Report(new DownloadItemProgress(
                    item.UniqueKey, DownloadStatus.Failed, 0, 0, null,
                    "Failed", null, ex.Message));
                return;
            }
        }
    }

    private async Task DownloadDirectMediaAsync(
        MediaItem item,
        string destPath,
        AppSettings settings,
        string? ffmpegPath,
        IProgress<DownloadItemProgress>? progress,
        Action<string>? log,
        PauseToken pauseToken,
        BandwidthThrottler throttler,
        TransferSpeedTracker speedTracker,
        CancellationToken ct)
    {
        var opTag = Guid.NewGuid().ToString("N")[..8];
        var partPath = CreateStagingPath(destPath, $"{opTag}.part");
        var preserveInOwnGalleryFolder = item.IsPartOfMultiItemGallery && settings.PutGalleriesInOwnFolder;
        string? convertedTempPath = null;
        string? taggedTempPath = null;

        try
        {
            var (finalSize, sha256) = await DownloadFileStreamAsync(
                item.MediaUrl,
                partPath,
                settings.UserAgent,
                rejectHtml: true,
                computeHash: settings.EnableContentHashDeduplication,
                pauseToken: pauseToken,
                throttler: throttler,
                speedTracker: speedTracker,
                onProgress: (downloaded, total) =>
                {
                    var pct = total is > 0 ? Math.Min(99.5, downloaded * 100.0 / total.Value) : 0;
                    var text = total is > 0
                        ? $"{FileNameHelper.FormatBytes(downloaded)} / {FileNameHelper.FormatBytes(total.Value)}"
                        : $"{FileNameHelper.FormatBytes(downloaded)}";
                    progress?.Report(new DownloadItemProgress(
                        item.UniqueKey, DownloadStatus.Downloading, pct, downloaded, total, text));
                },
                ct);

            // 1. Exact SHA-256 content deduplication
            // When PutGalleriesInOwnFolder is enabled, keep every slide inside its gallery folder
            // instead of skipping it because another post/folder had the same image.
            if (!preserveInOwnGalleryFolder &&
                settings.EnableContentHashDeduplication &&
                _history.TryFindExistingByHash(sha256, out var existingPath) &&
                !string.IsNullOrWhiteSpace(existingPath))
            {
                TryDeleteFile(partPath);
                _history.MarkDownloaded(item.UniqueKey, existingPath, sha256, finalSize, item);
                log?.Invoke($"Skipped duplicate content for {item.SuggestedFileName} (matches {Path.GetFileName(existingPath)})");
                progress?.Report(new DownloadItemProgress(
                    item.UniqueKey, DownloadStatus.Skipped, 100, finalSize, finalSize,
                    "Duplicate content", existingPath));
                return;
            }

            var activePath = partPath;
            var processor = _imageProcessor ?? new FfmpegImageProcessor(() => settings.FfmpegPath);

            // 2. Optional WebP -> JPG/PNG auto-conversion
            if (item.FileExtension.Equals(".webp", StringComparison.OrdinalIgnoreCase) &&
                settings.WebpConversionMode != WebpConversionMode.KeepOriginal)
            {
                var rawWebpTemp = CreateStagingPath(destPath, $"{opTag}.src.webp");
                await MoveFileWithRetryAsync(partPath, rawWebpTemp, ct);
                try
                {
                    progress?.Report(new DownloadItemProgress(
                        item.UniqueKey, DownloadStatus.Muxing, 94, finalSize, finalSize,
                        $"Converting WebP → {(settings.WebpConversionMode == WebpConversionMode.ConvertToPng ? "PNG" : "JPG")}..."));

                    convertedTempPath = await processor.ConvertWebpAsync(rawWebpTemp, settings.WebpConversionMode, ct);
                    if (!string.IsNullOrWhiteSpace(convertedTempPath) && File.Exists(convertedTempPath))
                    {
                        activePath = convertedTempPath;
                        finalSize = new FileInfo(activePath).Length;
                        if (settings.EnableContentHashDeduplication)
                            sha256 = await ComputeFileSha256Async(activePath, ct);
                    }
                    else
                    {
                        // Conversion unavailable — preserve original webp cleanly
                        destPath = Path.ChangeExtension(destPath, ".webp");
                        await MoveFileWithRetryAsync(rawWebpTemp, partPath, ct);
                        activePath = partPath;
                    }
                }
                finally
                {
                    TryDeleteFile(rawWebpTemp);
                }
            }

            // 3. Perceptual dHash visual deduplication (for still images)
            ulong? perceptualHash = null;
            var imgWidth = item.Width ?? 0;
            var imgHeight = item.Height ?? 0;
            var isStaticImage = item.Kind is MediaKind.Image or MediaKind.GalleryImage &&
                                !item.FileExtension.Equals(".gif", StringComparison.OrdinalIgnoreCase) &&
                                !item.FileExtension.Equals(".mp4", StringComparison.OrdinalIgnoreCase);

            if (isStaticImage && settings.EnablePerceptualDeduplication)
            {
                var analysis = await processor.AnalyzeImageAsync(activePath, ct);
                if (analysis is { PerceptualHash: ulong dHash })
                {
                    perceptualHash = dHash;
                    if (analysis.Width > 0) imgWidth = analysis.Width;
                    if (analysis.Height > 0) imgHeight = analysis.Height;

                    // Never skip slides belonging to a dedicated gallery folder, and never self-deduplicate
                    // two sibling slides from the exact same Reddit post!
                    if (!preserveInOwnGalleryFolder &&
                        _history.TryFindVisualDuplicate(dHash, PerceptualHashHelper.DefaultHammingThreshold, out var visualMatch, excludePostId: item.PostId) &&
                        visualMatch is not null)
                    {
                        var newArea = (long)imgWidth * imgHeight;
                        var oldArea = visualMatch.PixelArea;

                        if (settings.UpgradeLowerResVisualDuplicates && oldArea > 0 && newArea >= oldArea * 1.15)
                        {
                            // Upgrade existing lower-res file in place, but never delete slides out of an existing gallery folder!
                            var upgradedPath = await CommitFileToDestinationAsync(activePath, destPath, item, settings, log, ct);
                            if (visualMatch.Kind != MediaKind.GalleryImage &&
                                !string.Equals(visualMatch.LocalPath, upgradedPath, StringComparison.OrdinalIgnoreCase))
                            {
                                TryDeleteFile(visualMatch.LocalPath);
                            }

                            _history.ReplaceUpgradedRecord(
                                visualMatch.UniqueKey, item.UniqueKey, upgradedPath, sha256, finalSize, item, dHash, imgWidth, imgHeight);

                            log?.Invoke($"Upgraded visual duplicate to higher resolution ({imgWidth}×{imgHeight}): {Path.GetFileName(upgradedPath)}");
                            progress?.Report(new DownloadItemProgress(
                                item.UniqueKey, DownloadStatus.Completed, 100, finalSize, finalSize,
                                $"Upgraded HD ({imgWidth}×{imgHeight})", upgradedPath));
                            return;
                        }

                        TryDeleteFile(activePath);
                        _history.MarkDownloaded(item.UniqueKey, visualMatch.LocalPath, sha256, finalSize, item, dHash, imgWidth, imgHeight);
                        log?.Invoke($"Skipped visual duplicate {item.SuggestedFileName} (matches {Path.GetFileName(visualMatch.LocalPath)})");
                        progress?.Report(new DownloadItemProgress(
                            item.UniqueKey, DownloadStatus.Skipped, 100, finalSize, finalSize,
                            "Visual duplicate", visualMatch.LocalPath));
                        return;
                    }
                }
            }

            // 4. Optional MP4 metadata tagging for direct MP4 videos
            if (settings.EmbedMp4Metadata &&
                !string.IsNullOrWhiteSpace(ffmpegPath) &&
                destPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                taggedTempPath = CreateStagingPath(destPath, $"{opTag}.tag.mp4");
                try
                {
                    await FfmpegMuxer.RemuxWithMetadataAsync(ffmpegPath, activePath, taggedTempPath, BuildMetadataTags(item), ct);
                    if (File.Exists(taggedTempPath) && new FileInfo(taggedTempPath).Length > 0)
                    {
                        activePath = taggedTempPath;
                        finalSize = new FileInfo(activePath).Length;
                    }
                }
                catch
                {
                    TryDeleteFile(taggedTempPath);
                }
            }

            var committedPath = await CommitFileToDestinationAsync(activePath, destPath, item, settings, log, ct);
            _history.MarkDownloaded(item.UniqueKey, committedPath, sha256, finalSize, item, perceptualHash, imgWidth, imgHeight);

            progress?.Report(new DownloadItemProgress(
                item.UniqueKey, DownloadStatus.Completed, 100, finalSize, finalSize,
                $"Done ({FileNameHelper.FormatBytes(finalSize)})", committedPath));
        }
        finally
        {
            TryDeleteFile(partPath);
            if (!string.IsNullOrWhiteSpace(convertedTempPath)) TryDeleteFile(convertedTempPath);
            if (!string.IsNullOrWhiteSpace(taggedTempPath)) TryDeleteFile(taggedTempPath);
        }
    }

    private async Task DownloadRedditVideoAsync(
        MediaItem item,
        string destPath,
        AppSettings settings,
        string? ffmpegPath,
        IProgress<DownloadItemProgress>? progress,
        Action<string>? log,
        PauseToken pauseToken,
        BandwidthThrottler throttler,
        TransferSpeedTracker speedTracker,
        CancellationToken ct)
    {
        var videoUrl = item.MediaUrl;
        var audioUrl = item.AudioUrl;
        var expectsAudio = item.Kind != MediaKind.Gif && item.HasAudio != false;

        // 1. Parse DASH manifest to get highest quality video + exact audio track URL
        if (!string.IsNullOrWhiteSpace(item.DashManifestUrl))
        {
            try
            {
                progress?.Report(new DownloadItemProgress(
                    item.UniqueKey, DownloadStatus.Downloading, 2, 0, null, "Inspecting video streams..."));

                var mpdXml = await FetchTextAsync(item.DashManifestUrl, settings.UserAgent, ct);
                var tracks = DashManifestParser.Parse(mpdXml, item.DashManifestUrl);

                if (!string.IsNullOrWhiteSpace(tracks.VideoUrl))
                    videoUrl = tracks.VideoUrl;

                if (expectsAudio && !string.IsNullOrWhiteSpace(tracks.AudioUrl))
                    audioUrl = tracks.AudioUrl;

                if (tracks.UsesSegmentedTemplates &&
                    string.IsNullOrWhiteSpace(tracks.VideoUrl) &&
                    !string.IsNullOrWhiteSpace(ffmpegPath))
                {
                    await DownloadViaFfmpegManifestAsync(
                        item, item.DashManifestUrl, destPath, ffmpegPath, settings, progress, log, ct);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.Invoke($"DASH manifest parse fallback for {item.PostId}: {ex.Message}");
            }
        }

        if ((videoUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
             videoUrl.Contains(".mpd", StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(ffmpegPath))
        {
            await DownloadViaFfmpegManifestAsync(item, videoUrl, destPath, ffmpegPath, settings, progress, log, ct);
            return;
        }

        // 2. Fallback audio probe if MPD did not yield an audio track and post may have audio
        if (expectsAudio && string.IsNullOrWhiteSpace(audioUrl) &&
            videoUrl.Contains("v.redd.it", StringComparison.OrdinalIgnoreCase))
        {
            audioUrl = await ProbeLegacyAudioUrlAsync(videoUrl, settings.UserAgent, ct);
        }

        var opTag = Guid.NewGuid().ToString("N")[..8];
        var videoPart = CreateStagingPath(destPath, $"{opTag}.video.part");
        var audioPart = CreateStagingPath(destPath, $"{opTag}.audio.part");
        var muxPart = CreateStagingPath(destPath, $"{opTag}.mux.mp4");

        try
        {
            var (videoBytes, videoHash) = await DownloadFileStreamAsync(
                videoUrl,
                videoPart,
                settings.UserAgent,
                rejectHtml: true,
                computeHash: settings.EnableContentHashDeduplication && string.IsNullOrWhiteSpace(audioUrl),
                pauseToken: pauseToken,
                throttler: throttler,
                speedTracker: speedTracker,
                onProgress: (downloaded, total) =>
                {
                    var scale = !string.IsNullOrWhiteSpace(audioUrl) ? 80.0 : 98.0;
                    var pct = total is > 0 ? Math.Min(scale, downloaded * scale / total.Value) : 0;
                    var text = total is > 0
                        ? $"Video {FileNameHelper.FormatBytes(downloaded)} / {FileNameHelper.FormatBytes(total.Value)}"
                        : $"Video {FileNameHelper.FormatBytes(downloaded)}";
                    progress?.Report(new DownloadItemProgress(
                        item.UniqueKey, DownloadStatus.Downloading, pct, downloaded, total, text));
                },
                ct);

            // Download & mux audio if available
            if (!string.IsNullOrWhiteSpace(audioUrl))
            {
                if (!string.IsNullOrWhiteSpace(ffmpegPath))
                {
                    var audioOk = false;
                    try
                    {
                        progress?.Report(new DownloadItemProgress(
                            item.UniqueKey, DownloadStatus.Downloading, 82, videoBytes, null, "Downloading audio..."));
                        await DownloadFileStreamAsync(
                            audioUrl, audioPart, settings.UserAgent, rejectHtml: true,
                            computeHash: false, pauseToken: pauseToken, throttler: throttler,
                            speedTracker: speedTracker, onProgress: null, ct: ct);
                        audioOk = File.Exists(audioPart) && new FileInfo(audioPart).Length > 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log?.Invoke($"Audio stream unavailable for {item.PostId} ({ex.Message}); saving video only.");
                    }

                    if (audioOk)
                    {
                        progress?.Report(new DownloadItemProgress(
                            item.UniqueKey, DownloadStatus.Muxing, 92, videoBytes, null, "Muxing video + audio..."));
                        try
                        {
                            var metaTags = settings.EmbedMp4Metadata ? BuildMetadataTags(item) : null;
                            await FfmpegMuxer.MuxVideoAndAudioAsync(ffmpegPath, videoPart, audioPart, muxPart, ct, metaTags);
                            await FinalizeVideoFileAsync(muxPart, destPath, item, settings, "+ audio", null, progress, log, ct);
                            return;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            log?.Invoke($"FFmpeg mux failed for {item.PostId} ({ex.Message}); saving video-only stream.");
                        }
                    }
                }
                else
                {
                    log?.Invoke($"FFmpeg not configured — saved {item.SuggestedFileName} without audio track.");
                    await FinalizeVideoFileAsync(videoPart, destPath, item, settings, "video only — no FFmpeg", videoHash, progress, log, ct);
                    return;
                }
            }

            await FinalizeVideoFileAsync(videoPart, destPath, item, settings, null, videoHash, progress, log, ct);
        }
        finally
        {
            TryDeleteFile(videoPart);
            TryDeleteFile(audioPart);
            TryDeleteFile(muxPart);
        }
    }

    private async Task FinalizeVideoFileAsync(
        string sourceTempPath,
        string destPath,
        MediaItem item,
        AppSettings settings,
        string? note,
        string? precomputedHash,
        IProgress<DownloadItemProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var finalSize = new FileInfo(sourceTempPath).Length;
        var preserveInOwnGalleryFolder = item.IsPartOfMultiItemGallery && settings.PutGalleriesInOwnFolder;
        string? sha256 = precomputedHash;
        if (settings.EnableContentHashDeduplication && string.IsNullOrWhiteSpace(sha256))
        {
            sha256 = await ComputeFileSha256Async(sourceTempPath, ct);
        }

        if (!preserveInOwnGalleryFolder &&
            settings.EnableContentHashDeduplication &&
            _history.TryFindExistingByHash(sha256, out var existingPath) &&
            !string.IsNullOrWhiteSpace(existingPath))
        {
            TryDeleteFile(sourceTempPath);
            _history.MarkDownloaded(item.UniqueKey, existingPath, sha256, finalSize, item);
            log?.Invoke($"Skipped duplicate video {item.SuggestedFileName} (matches {Path.GetFileName(existingPath)})");
            progress?.Report(new DownloadItemProgress(
                item.UniqueKey, DownloadStatus.Skipped, 100, finalSize, finalSize,
                "Duplicate content", existingPath));
            return;
        }

        var committedPath = await CommitFileToDestinationAsync(sourceTempPath, destPath, item, settings, log, ct);
        _history.MarkDownloaded(item.UniqueKey, committedPath, sha256, finalSize, item);

        var statusLabel = string.IsNullOrWhiteSpace(note)
            ? $"Done ({FileNameHelper.FormatBytes(finalSize)})"
            : $"Done ({note}, {FileNameHelper.FormatBytes(finalSize)})";

        progress?.Report(new DownloadItemProgress(
            item.UniqueKey, DownloadStatus.Completed, 100, finalSize, finalSize, statusLabel, committedPath));
    }

    private async Task DownloadViaFfmpegManifestAsync(
        MediaItem item,
        string manifestUrl,
        string destPath,
        string ffmpegPath,
        AppSettings settings,
        IProgress<DownloadItemProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var opTag = Guid.NewGuid().ToString("N")[..8];
        var tempOut = CreateStagingPath(destPath, $"{opTag}.mux.mp4");
        try
        {
            progress?.Report(new DownloadItemProgress(
                item.UniqueKey, DownloadStatus.Muxing, 50, 0, null, "Streaming via FFmpeg..."));

            var metaTags = settings.EmbedMp4Metadata ? BuildMetadataTags(item) : null;
            await FfmpegMuxer.DownloadManifestStreamAsync(ffmpegPath, manifestUrl, settings.UserAgent, tempOut, ct, metaTags);
            await FinalizeVideoFileAsync(tempOut, destPath, item, settings, null, null, progress, log, ct);
        }
        finally
        {
            TryDeleteFile(tempOut);
        }
    }

    private async Task<(long Bytes, string? Sha256)> DownloadFileStreamAsync(
        string url,
        string targetPath,
        string userAgent,
        bool rejectHtml,
        bool computeHash,
        PauseToken pauseToken,
        BandwidthThrottler throttler,
        TransferSpeedTracker speedTracker,
        Action<long, long?>? onProgress,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddHeaders(req, userAgent);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var mediaType = resp.Content.Headers.ContentType?.MediaType;
        if (rejectHtml &&
            !string.IsNullOrWhiteSpace(mediaType) &&
            mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Remote host returned an HTML page instead of a media file.");
        }

        var totalBytes = resp.Content.Headers.ContentLength;
        using var hasher = computeHash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;

        await using var input = await resp.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read, 81920, useAsync: true);

        var buffer = new byte[65536];
        long downloaded = 0;
        var lastReport = Environment.TickCount64;
        int read;

        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await pauseToken.WaitWhilePausedAsync(ct);
            await throttler.ThrottleAsync(read, ct);

            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            hasher?.AppendData(buffer, 0, read);
            downloaded += read;
            speedTracker.Record(read);

            var now = Environment.TickCount64;
            if (onProgress is not null && now - lastReport >= 120)
            {
                lastReport = now;
                onProgress(downloaded, totalBytes);
            }
        }

        onProgress?.Invoke(downloaded, totalBytes ?? downloaded);
        var hashHex = hasher is not null ? Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant() : null;
        return (downloaded, hashHex);
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private void TrySaveHistorySafe(TimeSpan minInterval, Action<string>? log)
    {
        try
        {
            _history.SaveIfDirty(minInterval);
        }
        catch (Exception ex)
        {
            log?.Invoke($"Warning: deferred history save ({ex.Message})");
        }
    }

    private static string CreateStagingPath(string destPath, string suffix)
    {
        var stageDir = Path.Combine(Path.GetTempPath(), "RedditMediaDownloader", "stage");
        Directory.CreateDirectory(stageDir);
        var baseName = FileNameHelper.SanitizeAsciiSegment(Path.GetFileNameWithoutExtension(destPath), "item", 48);
        return Path.Combine(stageDir, $"{baseName}.{suffix}");
    }

    private static bool IsSameParentDirectory(string pathA, string pathB)
    {
        try
        {
            var dirA = Path.GetDirectoryName(Path.GetFullPath(pathA));
            var dirB = Path.GetDirectoryName(Path.GetFullPath(pathB));
            return !string.IsNullOrWhiteSpace(dirA) &&
                   string.Equals(dirA, dirB, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteEmptyDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;
        try
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir, recursive: false);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private async Task<string> CommitFileToDestinationAsync(
        string sourceTempPath,
        string destPath,
        MediaItem item,
        AppSettings settings,
        Action<string>? log,
        CancellationToken ct)
    {
        var targetPath = destPath;
        try
        {
            await CommitSingleTargetAsync(sourceTempPath, targetPath, item, settings, ct);
            return targetPath;
        }
        catch (Exception ex) when (IsInvalidFileNameError(ex))
        {
            TryDeleteEmptyDirectory(Path.GetDirectoryName(targetPath));
            var fallbackPath = FileNameHelper.BuildAsciiFallbackDestinationPath(targetPath, item, settings);
            log?.Invoke($"Used ASCII-safe destination '{Path.GetFileName(fallbackPath)}' for {item.PostId} ({ex.Message})");
            await CommitSingleTargetAsync(sourceTempPath, fallbackPath, item, settings, ct);
            return fallbackPath;
        }
    }

    private async Task CommitSingleTargetAsync(
        string sourceTempPath,
        string destPath,
        MediaItem item,
        AppSettings settings,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var lockKey = Path.GetFullPath(destPath);
        var stripeIndex = (StringComparer.OrdinalIgnoreCase.GetHashCode(lockKey) & int.MaxValue) % DestLockStripeCount;
        var gate = _destLockStripes[stripeIndex];
        await gate.WaitAsync(ct);
        try
        {
            await MoveFileWithRetryAsync(sourceTempPath, destPath, ct);
            ApplyPostTimestamp(destPath, item, settings);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task MoveFileWithRetryAsync(string sourcePath, string destPath, CancellationToken ct)
    {
        const int maxAttempts = 6;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                await Task.Delay(60 * attempt, ct);
            }
            catch (UnauthorizedAccessException) when (attempt < maxAttempts)
            {
                await Task.Delay(60 * attempt, ct);
            }
        }
    }

    private static MediaMetadataTags BuildMetadataTags(MediaItem item) => new(
        Title: item.PostTitle,
        Artist: $"u/{item.Author}",
        Album: $"r/{item.Subreddit}",
        Comment: item.PostPermalink,
        Date: item.CreatedUtc > DateTimeOffset.UnixEpoch ? item.CreatedUtc.UtcDateTime.ToString("yyyy-MM-dd") : null);

    private static void ApplyPostTimestamp(string filePath, MediaItem item, AppSettings settings)
    {
        if (!settings.PreservePostTimestamps || item.CreatedUtc <= DateTimeOffset.UnixEpoch)
            return;

        try
        {
            var utc = item.CreatedUtc.UtcDateTime;
            File.SetCreationTimeUtc(filePath, utc);
            File.SetLastWriteTimeUtc(filePath, utc);
        }
        catch
        {
            // Ignore filesystem timestamp restrictions
        }
    }

    private async Task<string> FetchTextAsync(string url, string userAgent, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddHeaders(req, userAgent);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private async Task<string?> ProbeLegacyAudioUrlAsync(string videoUrl, string userAgent, CancellationToken ct)
    {
        if (!Uri.TryCreate(videoUrl, UriKind.Absolute, out var uri))
            return null;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return null;

        var baseVideoUri = new Uri($"{uri.Scheme}://{uri.Host}/{segments[0]}/");

        foreach (var candidate in LegacyAudioCandidates)
        {
            var audioUri = new Uri(baseVideoUri, candidate);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, audioUri);
                AddHeaders(req, userAgent);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.IsSuccessStatusCode)
                    return audioUri.ToString();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Try next audio filename convention
            }
        }

        return null;
    }

    private static void AddHeaders(HttpRequestMessage req, string userAgent)
    {
        var ua = string.IsNullOrWhiteSpace(userAgent)
            ? "windows:RedditMediaDownloader:v2.0.0 (by /u/dotnet_desktop_app)"
            : userAgent.Trim();
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
    }

    private static bool IsInvalidFileNameError(Exception ex)
    {
        if (ex is PathTooLongException or ArgumentException)
            return true;

        if (ex is IOException ioEx)
        {
            // Win32 HRESULTs for invalid/illegal filename characters or length on SMB/NAS/NTFS:
            // 0x80070246 = ERROR_ILLEGAL_CHARACTER (582)
            // 0x8007007B = ERROR_INVALID_NAME (123)
            // 0x800700A1 = ERROR_BAD_PATHNAME (161)
            // 0x800700CE = ERROR_FILENAME_EXCED_RANGE (206)
            var code = ioEx.HResult & 0xFFFF;
            if (code is 582 or 123 or 161 or 206)
                return true;

            if (ioEx.Message.Contains("illegal character", StringComparison.OrdinalIgnoreCase) ||
                ioEx.Message.Contains("syntax is incorrect", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException { StatusCode: null or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout }
        or TaskCanceledException
        or IOException;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore temp file cleanup errors
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var stripe in _destLockStripes)
            stripe.Dispose();
    }
}
