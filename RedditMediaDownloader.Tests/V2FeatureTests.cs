using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.Tests;

public sealed class V2FeatureTests
{
    [Fact]
    public void GalleryItems_PutGalleriesInOwnFolder_GroupsInsideSubredditSubfolder()
    {
        var settings = new AppSettings
        {
            OutputDirectory = @"C:\Media",
            FolderOrganization = FolderOrganization.BySubreddit,
            PutGalleriesInOwnFolder = true
        };

        var galleryItem1 = new MediaItem
        {
            UniqueKey = "gal99_1",
            PostId = "gal99",
            Subreddit = "EarthPorn",
            Author = "hiker",
            PostTitle = "Alpine Ridge Trip",
            PostPermalink = "https://www.reddit.com/r/EarthPorn/comments/gal99/",
            Kind = MediaKind.GalleryImage,
            MediaUrl = "https://preview.redd.it/a.jpg",
            GalleryIndex = 1,
            GalleryTotal = 4,
            FileExtension = ".jpg",
            SuggestedFileName = FileNameHelper.BuildSuggestedFileName("gal99", "Alpine Ridge Trip", ".jpg", 1, 4)
        };

        var path = FileNameHelper.BuildDestinationPath(settings, galleryItem1);
        Assert.Equal(@"C:\Media\r_EarthPorn\gal99_Alpine Ridge Trip\01.jpg", path);

        // When disabled, falls back to flat file inside the subreddit folder
        settings.PutGalleriesInOwnFolder = false;
        var loosePath = FileNameHelper.BuildDestinationPath(settings, galleryItem1);
        Assert.Equal(@"C:\Media\r_EarthPorn\gal99_Alpine Ridge Trip_01.jpg", loosePath);
    }

    [Fact]
    public void CustomPathTemplate_RendersSingleAndGroupedGalleryPaths()
    {
        var settings = new AppSettings
        {
            OutputDirectory = @"C:\Archive",
            FolderOrganization = FolderOrganization.CustomTemplate,
            CustomPathTemplate = "{subreddit}\\{year}-{month}\\{post_id}_{title}",
            PutGalleriesInOwnFolder = true
        };

        var dt = new DateTimeOffset(2026, 8, 22, 12, 0, 0, TimeSpan.Zero);

        var single = new MediaItem
        {
            UniqueKey = "s1",
            PostId = "abc12",
            Subreddit = "wallpapers",
            Author = "artist",
            PostTitle = "Neon City",
            PostPermalink = "https://reddit.com/r/wallpapers/comments/abc12/",
            CreatedUtc = dt,
            Score = 1500,
            Kind = MediaKind.Image,
            MediaUrl = "https://i.redd.it/neon.png",
            FileExtension = ".png",
            SuggestedFileName = "abc12_Neon City.png"
        };

        var gallery2 = new MediaItem
        {
            UniqueKey = "g2",
            PostId = "xyz98",
            Subreddit = "wallpapers",
            Author = "artist",
            PostTitle = "Cyber Pack",
            PostPermalink = "https://reddit.com/r/wallpapers/comments/xyz98/",
            CreatedUtc = dt,
            Score = 2400,
            Kind = MediaKind.GalleryImage,
            MediaUrl = "https://i.redd.it/p2.jpg",
            GalleryIndex = 2,
            GalleryTotal = 6,
            FileExtension = ".jpg",
            SuggestedFileName = "xyz98_Cyber Pack_02.jpg"
        };

        Assert.Equal(@"C:\Archive\wallpapers\2026-08\abc12_Neon City.png", FileNameHelper.BuildDestinationPath(settings, single));
        Assert.Equal(@"C:\Archive\wallpapers\2026-08\xyz98_Cyber Pack\02.jpg", FileNameHelper.BuildDestinationPath(settings, gallery2));
    }

    [Fact]
    public void SmartFilters_ScoreAgeResolutionAndOrientation_FilterAccurately()
    {
        var oldUnix = DateTimeOffset.UtcNow.AddDays(-60).ToUnixTimeSeconds();
        var freshUnix = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds();

        var freshLandscapeJson = $$"""
        {
          "id": "wp1",
          "subreddit": "wallpapers",
          "author": "op",
          "title": "4K Lake",
          "score": 850,
          "created_utc": {{freshUnix}},
          "over_18": false,
          "url_overridden_by_dest": "https://i.redd.it/lake.jpg",
          "preview": { "images": [ { "source": { "url": "https://i.redd.it/lake.jpg", "width": 3840, "height": 2160 } } ] }
        }
        """;

        var oldPortraitJson = $$"""
        {
          "id": "wp2",
          "subreddit": "wallpapers",
          "author": "op",
          "title": "Old Phone",
          "score": 50,
          "created_utc": {{oldUnix}},
          "over_18": false,
          "url_overridden_by_dest": "https://i.redd.it/phone.jpg",
          "preview": { "images": [ { "source": { "url": "https://i.redd.it/phone.jpg", "width": 1080, "height": 1920 } } ] }
        }
        """;

        var filter = new MediaFilterOptions
        {
            MinScore = 500,
            MaxAgeDays = 14,
            MinWidth = 1920,
            MinHeight = 1080,
            OrientationFilter = OrientationFilter.Landscape
        };

        using var doc1 = JsonDocument.Parse(freshLandscapeJson);
        using var doc2 = JsonDocument.Parse(oldPortraitJson);

        var ok = Assert.Single(RedditMediaExtractor.ExtractFromPost(doc1.RootElement, filter));
        Assert.Equal(3840, ok.Width);
        Assert.Equal(2160, ok.Height);
        Assert.Equal(850, ok.Score);

        Assert.Empty(RedditMediaExtractor.ExtractFromPost(doc2.RootElement, filter));
    }

    [Fact]
    public void ExternalHostResolvers_ParseImgurRedGifsStreamableAndGiphyCleanly()
    {
        var ctx = new ExtractedPostContext(
            "p99", "pics", "alice", "External Album", "https://reddit.com/r/pics/comments/p99/",
            DateTimeOffset.UtcNow, 300, false, null, "https://imgur.com/a/abc123");

        // Imgur v1 album JSON
        const string imgurJson = """
        {
          "media": [
            { "id": "im1", "url": "https://i.imgur.com/im1.jpg", "mime_type": "image/jpeg", "width": 1600, "height": 900 },
            { "id": "im2", "url": "https://i.imgur.com/im2.png", "mime_type": "image/png", "width": 1200, "height": 800 }
          ]
        }
        """;
        var imgurItems = ImgurHostResolver.ParseImgurAlbumJson(imgurJson, ctx);
        Assert.Equal(2, imgurItems.Count);
        Assert.True(imgurItems[0].IsPartOfMultiItemGallery);
        Assert.Equal(1, imgurItems[0].GalleryIndex);
        Assert.Equal(2, imgurItems[1].GalleryIndex);

        // RedGifs JSON
        const string redGifsJson = """
        {
          "gif": {
            "hasAudio": true,
            "width": 1080,
            "height": 1920,
            "urls": { "hd": "https://media.redgifs.com/ClipHD.mp4", "poster": "https://thumbs.redgifs.com/p.jpg" }
          }
        }
        """;
        var rg = RedGifsHostResolver.ParseRedGifsJson(redGifsJson, ctx);
        Assert.NotNull(rg);
        Assert.Equal(MediaKind.Video, rg!.Kind);
        Assert.True(rg.HasAudio);
        Assert.Equal("https://media.redgifs.com/ClipHD.mp4", rg.MediaUrl);

        // Streamable JSON
        const string streamableJson = """
        {
          "thumbnail_url": "//cdn-cf-east.streamable.com/image/abc.jpg",
          "files": { "mp4": { "url": "https://cdn-cf-east.streamable.com/video/mp4/abc.mp4", "width": 1280, "height": 720 } }
        }
        """;
        var st = StreamableHostResolver.ParseStreamableJson(streamableJson, ctx);
        Assert.NotNull(st);
        Assert.Equal("https://cdn-cf-east.streamable.com/video/mp4/abc.mp4", st!.MediaUrl);
        Assert.Equal("https://cdn-cf-east.streamable.com/image/abc.jpg", st.ThumbnailUrl);

        // Giphy ID extraction + URL parser ExternalHost classification
        Assert.Equal("3o7aD2saalBwwftBIY", GiphyHostResolver.ExtractGiphyId(new Uri("https://giphy.com/gifs/cat-funny-3o7aD2saalBwwftBIY")));
        Assert.Equal(ParsedTargetKind.ExternalHost, RedditUrlParser.Parse("https://imgur.com/a/abc123").Kind);
        Assert.Equal(ParsedTargetKind.ExternalHost, RedditUrlParser.Parse("https://www.redgifs.com/watch/coolclip").Kind);
        Assert.Equal(ParsedTargetKind.ExternalHost, RedditUrlParser.Parse("https://streamable.com/abcd12").Kind);
    }

    [Fact]
    public void SecretProtector_And_SettingsStore_EncryptClientSecretWithDpapi()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "RMD_DPAPI_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var encrypted = SecretProtector.Protect("super-secret-value-123");
            Assert.StartsWith("dpapi:", encrypted);
            Assert.DoesNotContain("super-secret-value-123", encrypted);
            Assert.Equal("super-secret-value-123", SecretProtector.Unprotect(encrypted));

            var store = new SettingsStore(tempDir);
            var settings = new AppSettings
            {
                OAuthClientId = "my-client-id",
                OAuthClientSecret = "my-top-secret"
            };
            store.Save(settings);

            var rawDiskJson = File.ReadAllText(store.SettingsPath);
            Assert.DoesNotContain("my-top-secret", rawDiskJson);
            Assert.Contains("dpapi:", rawDiskJson);

            var reloaded = store.Load();
            Assert.Equal("my-client-id", reloaded.OAuthClientId);
            Assert.Equal("my-top-secret", reloaded.OAuthClientSecret);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadBatch_Sha256DeduplicatesRepostsAndPreservesTimestamps()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "RMD_DEDUP_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            byte[] identicalBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 42, 43, 44, 45, 46, 47, 48, 49];
            var postDate = new DateTimeOffset(2024, 5, 10, 14, 30, 0, TimeSpan.Zero);

            using var listener = new HttpListener();
            var port = GetFreePort();
            var prefix = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(prefix);
            listener.Start();
            using var srvCts = new CancellationTokenSource();
            var srvTask = Task.Run(async () =>
            {
                while (!srvCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); } catch { break; }
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "image/png";
                    ctx.Response.ContentLength64 = identicalBytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(identicalBytes);
                    ctx.Response.Close();
                }
            });

            var settings = new AppSettings
            {
                OutputDirectory = Path.Combine(tempRoot, "out"),
                FolderOrganization = FolderOrganization.BySubreddit,
                SkipExisting = true,
                UseHistoryTracking = true,
                EnableContentHashDeduplication = true,
                PreservePostTimestamps = true,
                MaxConcurrency = 1
            };

            var history = new DownloadHistoryStore(Path.Combine(tempRoot, "state"));
            using var downloader = new MediaDownloaderService(history);

            var orig = new MediaItem
            {
                UniqueKey = "orig_1",
                PostId = "orig1",
                Subreddit = "subA",
                Author = "op1",
                PostTitle = "Original Post",
                PostPermalink = "https://reddit.com/r/subA/comments/orig1/",
                CreatedUtc = postDate,
                Kind = MediaKind.Image,
                MediaUrl = prefix + "one.png",
                FileExtension = ".png",
                SuggestedFileName = "orig1_Original Post.png"
            };

            var repost = new MediaItem
            {
                UniqueKey = "repost_2",
                PostId = "rep2",
                Subreddit = "subB",
                Author = "op2",
                PostTitle = "Same Image Reposted",
                PostPermalink = "https://reddit.com/r/subB/comments/rep2/",
                CreatedUtc = DateTimeOffset.UtcNow,
                Kind = MediaKind.Image,
                MediaUrl = prefix + "two.png",
                FileExtension = ".png",
                SuggestedFileName = "rep2_Same Image Reposted.png"
            };

            var reports = new List<DownloadItemProgress>();
            var progress = new SyncProgress<DownloadItemProgress>(p => { lock (reports) reports.Add(p); });

            await downloader.DownloadBatchAsync([orig, repost], settings, progress);

            var origPath = FileNameHelper.BuildDestinationPath(settings, orig);
            var repostPath = FileNameHelper.BuildDestinationPath(settings, repost);

            Assert.True(File.Exists(origPath));
            Assert.False(File.Exists(repostPath)); // Deduplicated!
            Assert.Contains(reports, r => r.UniqueKey == "repost_2" && r.Status == DownloadStatus.Skipped && r.StatusText.Contains("Duplicate"));

            // Original post timestamp preserved on disk!
            Assert.Equal(postDate.UtcDateTime, File.GetLastWriteTimeUtc(origPath));

            srvCts.Cancel();
            listener.Stop();
            await srvTask;
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task PauseTokenSource_PausesAndResumesCleanly()
    {
        var pts = new PauseTokenSource();
        pts.Pause();
        Assert.True(pts.IsPaused);

        var resumed = false;
        var waiter = Task.Run(async () =>
        {
            await pts.Token.WaitWhilePausedAsync();
            resumed = true;
        });

        await Task.Delay(60);
        Assert.False(resumed);

        pts.Resume();
        await waiter.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(resumed);
        Assert.False(pts.IsPaused);
    }

    [Fact]
    public void WatchlistStore_SavesAndLoadsEntries()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "RMD_WL_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new WatchlistStore(tempDir);
            store.Save([
                new WatchlistEntry { SourceMode = SourceMode.Subreddit, Target = "EarthPorn", IsUnlimited = true, DeepSweep = true },
                new WatchlistEntry { SourceMode = SourceMode.User, Target = "artist1", Limit = 200 }
            ]);

            var loaded = store.Load();
            Assert.Equal(2, loaded.Count);
            Assert.Equal("r/EarthPorn", loaded[0].DisplayLabel);
            Assert.True(loaded[0].IsUnlimited);
            Assert.Equal("u/artist1", loaded[1].DisplayLabel);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
