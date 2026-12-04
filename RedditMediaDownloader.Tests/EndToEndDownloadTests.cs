using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.Tests;

public sealed class EndToEndDownloadTests
{
    [Fact]
    public async Task DownloadBatch_DirectImage_DownloadsAndThenSkipsOnSecondRun()
    {
        var tempRoot = CreateTempDir();
        try
        {
            byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8];

            using var server = new LocalMediaServer(new Dictionary<string, (string ContentType, byte[] Body)>
            {
                ["/sample.png"] = ("image/png", fakePng),
                ["/broken.jpg"] = ("text/html; charset=utf-8", Encoding.UTF8.GetBytes("<html>Not found</html>"))
            });

            var settings = new AppSettings
            {
                OutputDirectory = Path.Combine(tempRoot, "out"),
                FolderOrganization = FolderOrganization.BySubreddit,
                SkipExisting = true,
                UseHistoryTracking = true,
                MaxConcurrency = 2
            };

            var history = new DownloadHistoryStore(Path.Combine(tempRoot, "state"));
            using var downloader = new MediaDownloaderService(history);

            var goodItem = new MediaItem
            {
                UniqueKey = "img_ok_1",
                PostId = "ok1",
                Subreddit = "testsub",
                Author = "tester",
                PostTitle = "Sample PNG",
                PostPermalink = "https://www.reddit.com/r/testsub/comments/ok1/",
                Kind = MediaKind.Image,
                MediaUrl = server.Url("/sample.png"),
                FileExtension = ".png",
                SuggestedFileName = FileNameHelper.BuildSuggestedFileName("ok1", "Sample PNG", ".png")
            };

            var htmlItem = new MediaItem
            {
                UniqueKey = "img_html_2",
                PostId = "bad2",
                Subreddit = "testsub",
                Author = "tester",
                PostTitle = "Broken Link",
                PostPermalink = "https://www.reddit.com/r/testsub/comments/bad2/",
                Kind = MediaKind.Image,
                MediaUrl = server.Url("/broken.jpg"),
                FileExtension = ".jpg",
                SuggestedFileName = FileNameHelper.BuildSuggestedFileName("bad2", "Broken Link", ".jpg")
            };

            var reports = new List<DownloadItemProgress>();
            var progress = new SyncProgress<DownloadItemProgress>(p => { lock (reports) reports.Add(p); });

            await downloader.DownloadBatchAsync([goodItem, htmlItem], settings, progress);

            var expectedPath = FileNameHelper.BuildDestinationPath(settings, goodItem);
            Assert.True(File.Exists(expectedPath));
            Assert.Equal(fakePng, await File.ReadAllBytesAsync(expectedPath));

            // HTML response must fail cleanly and leave no file or .part behind
            var badPath = FileNameHelper.BuildDestinationPath(settings, htmlItem);
            Assert.False(File.Exists(badPath));
            Assert.False(File.Exists(badPath + ".part"));
            Assert.Contains(reports, r => r.UniqueKey == "img_html_2" && r.Status == DownloadStatus.Failed);

            // Second run must skip existing file
            reports.Clear();
            await downloader.DownloadBatchAsync([goodItem], settings, progress);
            Assert.Contains(reports, r => r.UniqueKey == "img_ok_1" && r.Status == DownloadStatus.Skipped);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadStream_StreamsProducerPagesConcurrently()
    {
        var tempRoot = CreateTempDir();
        try
        {
            using var server = new LocalMediaServer(new Dictionary<string, (string ContentType, byte[] Body)>
            {
                ["/a.gif"] = ("image/gif", Encoding.ASCII.GetBytes("GIF89a\x01\x00\x01\x00\x00\x00\x00;A")),
                ["/b.gif"] = ("image/gif", Encoding.ASCII.GetBytes("GIF89a\x01\x00\x01\x00\x00\x00\x00;B")),
                ["/c.gif"] = ("image/gif", Encoding.ASCII.GetBytes("GIF89a\x01\x00\x01\x00\x00\x00\x00;C"))
            });

            var settings = new AppSettings
            {
                OutputDirectory = Path.Combine(tempRoot, "out"),
                FolderOrganization = FolderOrganization.Flat,
                SkipExisting = false,
                UseHistoryTracking = true,
                MaxConcurrency = 3
            };

            var history = new DownloadHistoryStore(Path.Combine(tempRoot, "state"));
            using var downloader = new MediaDownloaderService(history);

            var channel = Channel.CreateUnbounded<MediaItem>();
            var completedCount = 0;
            var progress = new SyncProgress<DownloadItemProgress>(p =>
            {
                if (p.Status == DownloadStatus.Completed)
                    Interlocked.Increment(ref completedCount);
            });

            var consumer = downloader.DownloadStreamAsync(channel.Reader, settings, progress);

            foreach (var name in new[] { "a", "b", "c" })
            {
                await channel.Writer.WriteAsync(new MediaItem
                {
                    UniqueKey = $"stream_{name}",
                    PostId = name,
                    Subreddit = "gifs",
                    Author = "tester",
                    PostTitle = $"Clip {name}",
                    PostPermalink = $"https://www.reddit.com/r/gifs/comments/{name}/",
                    Kind = MediaKind.Gif,
                    MediaUrl = server.Url($"/{name}.gif"),
                    FileExtension = ".gif",
                    SuggestedFileName = FileNameHelper.BuildSuggestedFileName(name, $"Clip {name}", ".gif")
                });
            }
            channel.Writer.Complete();

            await consumer;

            Assert.Equal(3, completedCount);
            Assert.Equal(3, history.Count);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadBatch_DashVideoWithAudio_MuxesCleanlyWithFfmpeg()
    {
        var ffmpegPath = FfmpegMuxer.ResolveFfmpegPath(null);
        if (string.IsNullOrWhiteSpace(ffmpegPath))
            return; // Skip only if FFmpeg is not installed on test host

        var tempRoot = CreateTempDir();
        try
        {
            var srcVideo = Path.Combine(tempRoot, "DASH_720.mp4");
            var srcAudio = Path.Combine(tempRoot, "DASH_AUDIO_128.mp4");

            // Generate tiny 0.5s synthetic video-only and audio-only MP4 fixtures via FFmpeg
            await RunProcessAsync(ffmpegPath, ["-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=blue:s=160x120:d=0.5",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", srcVideo]);

            await RunProcessAsync(ffmpegPath, ["-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=0.5",
                "-c:a", "aac", srcAudio]);

            var mpdXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
              <Period>
                <AdaptationSet contentType="video" mimeType="video/mp4">
                  <Representation bandwidth="1200000" height="720">
                    <BaseURL>DASH_720.mp4</BaseURL>
                  </Representation>
                </AdaptationSet>
                <AdaptationSet contentType="audio" mimeType="audio/mp4">
                  <Representation bandwidth="128000">
                    <BaseURL>DASH_AUDIO_128.mp4</BaseURL>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

            using var server = new LocalMediaServer(new Dictionary<string, (string ContentType, byte[] Body)>
            {
                ["/vid42/DASHPlaylist.mpd"] = ("application/dash+xml", Encoding.UTF8.GetBytes(mpdXml)),
                ["/vid42/DASH_720.mp4"] = ("video/mp4", await File.ReadAllBytesAsync(srcVideo)),
                ["/vid42/DASH_AUDIO_128.mp4"] = ("audio/mp4", await File.ReadAllBytesAsync(srcAudio))
            });

            var settings = new AppSettings
            {
                OutputDirectory = Path.Combine(tempRoot, "out"),
                FolderOrganization = FolderOrganization.Flat,
                SkipExisting = false,
                UseHistoryTracking = false,
                FfmpegPath = ffmpegPath
            };

            var history = new DownloadHistoryStore(Path.Combine(tempRoot, "state"));
            using var downloader = new MediaDownloaderService(history);

            var videoItem = new MediaItem
            {
                UniqueKey = "vid42_video",
                PostId = "vid42",
                Subreddit = "videos",
                Author = "creator",
                PostTitle = "Muxed Test Video",
                PostPermalink = "https://www.reddit.com/r/videos/comments/vid42/",
                Kind = MediaKind.Video,
                MediaUrl = server.Url("/vid42/DASH_720.mp4"),
                DashManifestUrl = server.Url("/vid42/DASHPlaylist.mpd"),
                HasAudio = true,
                FileExtension = ".mp4",
                SuggestedFileName = FileNameHelper.BuildSuggestedFileName("vid42", "Muxed Test Video", ".mp4")
            };

            var reports = new List<DownloadItemProgress>();
            var progress = new SyncProgress<DownloadItemProgress>(p => { lock (reports) reports.Add(p); });

            await downloader.DownloadBatchAsync([videoItem], settings, progress);

            var finalPath = FileNameHelper.BuildDestinationPath(settings, videoItem);
            Assert.True(File.Exists(finalPath));
            Assert.True(new FileInfo(finalPath).Length > 0);
            Assert.Contains(reports, r => r.Status == DownloadStatus.Completed && r.StatusText.Contains("+ audio"));

            // Verify FFmpeg sees both Video and Audio streams inside the muxed MP4
            var probeStderr = await ProbeStreamsAsync(ffmpegPath, finalPath);
            Assert.Contains("Video:", probeStderr);
            Assert.Contains("Audio:", probeStderr);

            // Verify zero temp files left behind
            Assert.False(File.Exists(finalPath + ".video.part"));
            Assert.False(File.Exists(finalPath + ".audio.part"));
            Assert.False(File.Exists(finalPath + ".mux.mp4"));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    private static async Task RunProcessAsync(string fileName, string[] args)
    {
        var psi = new ProcessStartInfo { FileName = fileName, UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, $"Process failed ({proc.ExitCode}): {err}");
    }

    private static async Task<string> ProbeStreamsAsync(string ffmpegPath, string filePath)
    {
        var psi = new ProcessStartInfo { FileName = ffmpegPath, UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(filePath);
        using var proc = Process.Start(psi)!;
        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return err;
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "RedditMediaDownloader_Tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class LocalMediaServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, (string ContentType, byte[] Body)> _routes;
        private readonly CancellationTokenSource _cts = new();
        private readonly string _prefix;

        public LocalMediaServer(Dictionary<string, (string ContentType, byte[] Body)> routes)
        {
            _routes = routes;
            var port = GetFreePort();
            _prefix = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(_prefix + "/");
            _listener.Start();
            _ = Task.Run(ServeLoopAsync);
        }

        public string Url(string path) => _prefix + path;

        private async Task ServeLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch
                {
                    break;
                }

                var path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (_routes.TryGetValue(path, out var entry))
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = entry.ContentType;
                    ctx.Response.ContentLength64 = entry.Body.Length;
                    if (!string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                        await ctx.Response.OutputStream.WriteAsync(entry.Body);
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                }

                ctx.Response.Close();
            }
        }

        private static int GetFreePort()
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            _cts.Dispose();
        }
    }
}
