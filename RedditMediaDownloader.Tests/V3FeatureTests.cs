using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.Tests;

public sealed class V3FeatureTests
{
    [Fact]
    public void PerceptualHashHelper_DetectsIdenticalAndNearDuplicates()
    {
        var gradA = new byte[72];
        var gradB = new byte[72];
        var inverted = new byte[72];

        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 9; x++)
            {
                var v = (byte)(x * 28);
                gradA[y * 9 + x] = v;
                gradB[y * 9 + x] = (byte)Math.Min(255, v + (x == 4 && y == 3 ? 3 : 0));
                inverted[y * 9 + x] = (byte)(255 - v);
            }
        }

        var hA = PerceptualHashHelper.ComputeDHashFrom9x8Gray(gradA);
        var hB = PerceptualHashHelper.ComputeDHashFrom9x8Gray(gradB);
        var hInv = PerceptualHashHelper.ComputeDHashFrom9x8Gray(inverted);

        Assert.Equal(0, PerceptualHashHelper.HammingDistance(hA, hA));
        Assert.True(PerceptualHashHelper.IsNearDuplicate(hA, hB));
        Assert.False(PerceptualHashHelper.IsNearDuplicate(hA, hInv));
    }

    [Fact]
    public void KeywordAndFlairFilters_MatchAndExcludeProperly()
    {
        const string json = """
        {
          "id": "fl1",
          "subreddit": "EarthPorn",
          "author": "photographer",
          "title": "Golden Sunset Over Mount Rainier [OC]",
          "link_flair_text": "Wallpaper 4K",
          "score": 1200,
          "over_18": false,
          "url_overridden_by_dest": "https://i.redd.it/rainier.jpg"
        }
        """;

        using var doc = JsonDocument.Parse(json);

        var okFilter = new MediaFilterOptions
        {
            IncludeKeywords = "sunset, alpine",
            ExcludeKeywords = "meme, screenshot",
            FlairFilter = "Wallpaper"
        };
        var item = Assert.Single(RedditMediaExtractor.ExtractFromPost(doc.RootElement, okFilter));
        Assert.Equal("Wallpaper 4K", item.Flair);

        var excludedFilter = new MediaFilterOptions { ExcludeKeywords = "rainier" };
        Assert.Empty(RedditMediaExtractor.ExtractFromPost(doc.RootElement, excludedFilter));

        var wrongFlair = new MediaFilterOptions { FlairFilter = "Discussion" };
        Assert.Empty(RedditMediaExtractor.ExtractFromPost(doc.RootElement, wrongFlair));
    }

    [Fact]
    public void QueuePersistenceStore_SavesLoadsAndClearsPendingItems()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "RMD_QSTORE_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new QueuePersistenceStore(tempDir);
            var sample = new MediaItem
            {
                UniqueKey = "q1",
                PostId = "p1",
                Subreddit = "pics",
                Author = "alice",
                PostTitle = "Pending Shot",
                PostPermalink = "https://reddit.com/r/pics/comments/p1/",
                Flair = "OC",
                Kind = MediaKind.Image,
                MediaUrl = "https://i.redd.it/p1.jpg",
                FileExtension = ".jpg",
                SuggestedFileName = "p1_Pending Shot.jpg"
            };

            store.SavePending([sample]);
            var loaded = store.LoadPending();
            var restored = Assert.Single(loaded);
            Assert.Equal("q1", restored.UniqueKey);
            Assert.Equal("OC", restored.Flair);

            store.Clear();
            Assert.Empty(store.LoadPending());
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadBatch_VisualDuplicate_SkipsLowerResAndUpgradesToHd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "RMD_VISDUP_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            // Different bytes (so SHA-256 won't trigger), same visual dHash!
            var routes = new Dictionary<string, byte[]>
            {
                ["/med.jpg"] = [1, 2, 3, 4, 5, 6, 7, 8],
                ["/low.jpg"] = [9, 10, 11, 12, 13, 14, 15, 16],
                ["/hd.jpg"] = [17, 18, 19, 20, 21, 22, 23, 24]
            };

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
                    var p = ctx.Request.Url?.AbsolutePath ?? "/";
                    var body = routes[p];
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "image/jpeg";
                    ctx.Response.ContentLength64 = body.Length;
                    await ctx.Response.OutputStream.WriteAsync(body);
                    ctx.Response.Close();
                }
            });

            var fakeProcessor = new StubVisualProcessor();
            var history = new DownloadHistoryStore(Path.Combine(tempRoot, "state"));
            using var downloader = new MediaDownloaderService(history, fakeProcessor);

            var settings = new AppSettings
            {
                OutputDirectory = Path.Combine(tempRoot, "out"),
                FolderOrganization = FolderOrganization.Flat,
                SkipExisting = true,
                EnableContentHashDeduplication = true,
                EnablePerceptualDeduplication = true,
                UpgradeLowerResVisualDuplicates = true,
                MaxConcurrency = 1
            };

            MediaItem MakeItem(string id, string path, string title) => new()
            {
                UniqueKey = id,
                PostId = id,
                Subreddit = "pics",
                Author = "u",
                PostTitle = title,
                PostPermalink = "https://reddit.com/r/pics/comments/" + id,
                Kind = MediaKind.Image,
                MediaUrl = prefix + path.TrimStart('/'),
                FileExtension = ".jpg",
                SuggestedFileName = $"{id}_{title}.jpg"
            };

            var reports = new List<DownloadItemProgress>();
            var progress = new SyncProgress<DownloadItemProgress>(p => { lock (reports) reports.Add(p); });

            var med = MakeItem("med1", "/med.jpg", "MedRes");
            var low = MakeItem("low2", "/low.jpg", "LowRes");
            var hd = MakeItem("hd3", "/hd.jpg", "HighRes");

            await downloader.DownloadBatchAsync([med, low, hd], settings, progress);

            var medPath = FileNameHelper.BuildDestinationPath(settings, med);
            var lowPath = FileNameHelper.BuildDestinationPath(settings, low);
            var hdPath = FileNameHelper.BuildDestinationPath(settings, hd);

            // Low-res visual duplicate was skipped
            Assert.False(File.Exists(lowPath));
            Assert.Contains(reports, r => r.UniqueKey == "low2" && r.Status == DownloadStatus.Skipped && r.StatusText.Contains("Visual duplicate"));

            // HD visual duplicate upgraded and replaced medium-res copy!
            Assert.False(File.Exists(medPath));
            Assert.True(File.Exists(hdPath));
            Assert.Contains(reports, r => r.UniqueKey == "hd3" && r.Status == DownloadStatus.Completed && r.StatusText.Contains("Upgraded HD"));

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
    public async Task WebpConversion_And_Mp4MetadataTagging_WorkWithFfmpeg()
    {
        var ffmpeg = FfmpegMuxer.ResolveFfmpegPath(null);
        if (string.IsNullOrWhiteSpace(ffmpeg))
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "RMD_META_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            // Verify WebP target extension rewrites cleanly
            var webpSettings = new AppSettings
            {
                OutputDirectory = tempDir,
                FolderOrganization = FolderOrganization.Flat,
                WebpConversionMode = WebpConversionMode.ConvertToJpg
            };
            var webpItem = new MediaItem
            {
                UniqueKey = "w1", PostId = "w1", Subreddit = "pics", Author = "a",
                PostTitle = "Test", PostPermalink = "https://reddit.com/r/pics/comments/w1/",
                Kind = MediaKind.Image, MediaUrl = "https://preview.redd.it/w1.webp",
                FileExtension = ".webp", SuggestedFileName = "w1_Test.webp"
            };
            Assert.EndsWith(".jpg", FileNameHelper.BuildDestinationPath(webpSettings, webpItem));

            // Test real FFmpeg MP4 metadata tagging
            var rawMp4 = Path.Combine(tempDir, "raw.mp4");
            var taggedMp4 = Path.Combine(tempDir, "tagged.mp4");

            await RunFfmpegAsync(ffmpeg, ["-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=red:s=64x64:d=0.3", "-c:v", "libx264", "-pix_fmt", "yuv420p", rawMp4]);

            var tags = new MediaMetadataTags("Sunset Clip", "u/tester", "r/EarthPorn", "https://www.reddit.com/r/EarthPorn/comments/abc/", "2026-07-04");
            await FfmpegMuxer.RemuxWithMetadataAsync(ffmpeg, rawMp4, taggedMp4, tags);

            Assert.True(File.Exists(taggedMp4));

            var psi = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(taggedMp4);
            using var proc = Process.Start(psi)!;
            var probe = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.Contains("Sunset Clip", probe);
            Assert.Contains("u/tester", probe);
            Assert.Contains("r/EarthPorn", probe);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void UserDownloads_AllGoIntoSingleUserFolder_NeverScatteredAcrossSubreddits()
    {
        var settings = new AppSettings
        {
            OutputDirectory = @"C:\Media",
            FolderOrganization = FolderOrganization.BySubreddit, // Even if existing settings had BySubreddit!
            GroupUserDownloadsInUserFolder = true,
            PutGalleriesInOwnFolder = true
        };

        var postedInPics = new MediaItem
        {
            UniqueKey = "u1",
            PostId = "p101",
            Subreddit = "pics",
            Author = "alice",
            PostTitle = "Morning Coffee",
            PostPermalink = "https://reddit.com/r/pics/comments/p101/",
            Kind = MediaKind.Image,
            MediaUrl = "https://i.redd.it/p101.jpg",
            FileExtension = ".jpg",
            SuggestedFileName = "p101_Morning Coffee.jpg",
            SourceOriginKind = SourceMode.User,
            SourceOriginName = "alice"
        };

        var postedInEarthPornGallery = new MediaItem
        {
            UniqueKey = "u2_1",
            PostId = "p202",
            Subreddit = "EarthPorn",
            Author = "alice",
            PostTitle = "Mountain Album",
            PostPermalink = "https://reddit.com/r/EarthPorn/comments/p202/",
            Kind = MediaKind.GalleryImage,
            MediaUrl = "https://i.redd.it/p202_1.jpg",
            GalleryIndex = 1,
            GalleryTotal = 3,
            FileExtension = ".jpg",
            SuggestedFileName = "p202_Mountain Album_01.jpg",
            SourceOriginKind = SourceMode.User,
            SourceOriginName = "alice"
        };

        var profileSelfSubPost = new MediaItem
        {
            UniqueKey = "u3",
            PostId = "p303",
            Subreddit = "u_bob",
            Author = "bob",
            PostTitle = "Profile Sketch",
            PostPermalink = "https://reddit.com/user/bob/comments/p303/",
            Kind = MediaKind.Image,
            MediaUrl = "https://i.redd.it/p303.png",
            FileExtension = ".png",
            SuggestedFileName = "p303_Profile Sketch.png"
        };

        Assert.Equal(@"C:\Media\u_alice\p101_Morning Coffee.jpg", FileNameHelper.BuildDestinationPath(settings, postedInPics));
        Assert.Equal(@"C:\Media\u_alice\p202_Mountain Album\01.jpg", FileNameHelper.BuildDestinationPath(settings, postedInEarthPornGallery));
        Assert.Equal(@"C:\Media\u_bob\p303_Profile Sketch.png", FileNameHelper.BuildDestinationPath(settings, profileSelfSubPost));
    }

    [Fact]
    public async Task DownloadHistoryStore_ConcurrentParallelSaves_NeverThrowFileLockException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rmd_hist_stress_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new DownloadHistoryStore(tempDir);

            // Seed enough entries so serialization takes noticeable disk/CPU time
            for (var i = 0; i < 400; i++)
                store.MarkDownloaded($"seed_{i}", Path.Combine(tempDir, $"f_{i}.jpg"), $"sha_{i:D8}", 12345);

            var tasks = Enumerable.Range(0, 10).Select(worker => Task.Run(() =>
            {
                for (var iter = 0; iter < 15; iter++)
                {
                    store.MarkDownloaded($"w{worker}_i{iter}", Path.Combine(tempDir, $"w{worker}_{iter}.jpg"), $"hash_{worker}_{iter}", 4096);
                    if (iter % 2 == 0)
                        store.Save();
                    else
                        store.SaveIfDirty(TimeSpan.Zero);
                }
            })).ToArray();

            await Task.WhenAll(tasks);

            var reloaded = new DownloadHistoryStore(tempDir);
            Assert.Equal(400 + 10 * 15, reloaded.Count);
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadBatch_ConcurrentItemsTargetingSameDestinationPath_NoFileLockErrors()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rmd_samepath_stress_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var port = GetFreePort();
        var prefix = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var payload = new byte[16384];
                        Random.Shared.NextBytes(payload);
                        ctx.Response.ContentType = "image/jpeg";
                        ctx.Response.ContentLength64 = payload.Length;
                        await ctx.Response.OutputStream.WriteAsync(payload);
                        ctx.Response.Close();
                    }
                    catch { }
                });
            }
        });

        try
        {
            var history = new DownloadHistoryStore(Path.Combine(tempDir, "state"));
            using var downloader = new MediaDownloaderService(history);
            var settings = new AppSettings
            {
                OutputDirectory = Path.Combine(tempDir, "out"),
                FolderOrganization = FolderOrganization.Flat,
                SkipExisting = false,
                UseHistoryTracking = false,
                EnableContentHashDeduplication = false,
                EnablePerceptualDeduplication = false,
                MaxConcurrency = 8
            };

            // 8 distinct items all resolving to the EXACT same destination filename simultaneously!
            var items = Enumerable.Range(1, 8).Select(i => new MediaItem
            {
                UniqueKey = $"collide_{i}",
                PostId = "sameid",
                Subreddit = "pics",
                Author = "tester",
                PostTitle = "Same Target File",
                PostPermalink = "https://reddit.com/r/pics/comments/sameid/",
                Kind = MediaKind.Image,
                MediaUrl = $"{prefix}img_{i}.jpg",
                FileExtension = ".jpg",
                SuggestedFileName = "sameid_Same Target File.jpg"
            }).ToList();

            var errors = new List<string>();
            var completed = 0;
            var progress = new SyncProgress<DownloadItemProgress>(p =>
            {
                if (p.Status == DownloadStatus.Failed)
                    lock (errors) errors.Add(p.ErrorMessage ?? "Failed");
                else if (p.Status == DownloadStatus.Completed)
                    Interlocked.Increment(ref completed);
            });

            await downloader.DownloadBatchAsync(items, settings, progress);

            var expectedPath = FileNameHelper.BuildDestinationPath(settings, items[0]);
            Assert.Empty(errors);
            Assert.Equal(8, completed);
            Assert.True(File.Exists(expectedPath));
            Assert.Empty(Directory.GetFiles(settings.OutputDirectory, "*.part"));
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void FileNameHelper_EmojiTruncationNonCharsAndSmbLimits_NeverEmitIllegalSurrogates()
    {
        // Emoji sits right across index 63/64 — old Substring(0, 64) sliced the UTF-16 surrogate pair in half!
        var titleWithSplitEmoji = new string('a', 63) + "🔥🚀✨" + " trailing text";
        var sanitized = FileNameHelper.SanitizeSegment(titleWithSplitEmoji, "media", 64);

        // Must be 100% valid Unicode (zero unpaired surrogates) so Linux/Samba SMB never throws Win32 582
        Assert.True(sanitized.Length <= 64);
        Assert.Equal(new string('a', 63), sanitized);
        foreach (var ch in sanitized)
            Assert.False(char.IsSurrogate(ch));

        // Direct unpaired surrogates + Unicode noncharacters (0xFFFF, 0xFFFE, 0xFDD0) + BiDi format + C1 controls
        var toxic = "Hello\uD83DWorld\uDC00Test\uFFFF\uFFFE\uFDD0\u202E\u0085End";
        var cleanedToxic = FileNameHelper.SanitizeSegment(toxic, "media", 64);
        Assert.Equal("HelloWorldTest End", cleanedToxic);

        // Many 4-byte emojis must stay well within Linux/Samba's 255-byte NAME_MAX limit
        var allEmojis = string.Concat(Enumerable.Repeat("🔥", 50));
        var bounded = FileNameHelper.SanitizeSegment(allEmojis, "media", 64, maxUtf8Bytes: 120);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(bounded) <= 120);
        Assert.True(System.Text.Rune.IsValid(bounded[0]) || char.IsHighSurrogate(bounded[0]));
        Assert.Equal(bounded, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(bounded)));

        // Imgur query-bearing extensions like ".jpg?1" must normalize cleanly without '?'
        Assert.Equal(".jpg", FileNameHelper.NormalizeExtension(".jpg?1"));
        Assert.Equal(".png", FileNameHelper.NormalizeExtension("png?width=800#frag"));

        // Pre-existing queued item with a broken surrogate in SuggestedFileName must be healed by BuildDestinationPath
        var brokenItem = new MediaItem
        {
            UniqueKey = "broken_1",
            PostId = "p999",
            Subreddit = "pics",
            Author = "user",
            PostTitle = titleWithSplitEmoji,
            PostPermalink = "https://reddit.com/r/pics/comments/p999/",
            Kind = MediaKind.Image,
            MediaUrl = "https://i.redd.it/p999.jpg",
            FileExtension = ".jpg?1",
            SuggestedFileName = "p999_" + new string('x', 58) + "\uD83D.jpg?1"
        };
        var dest = FileNameHelper.BuildDestinationPath(new AppSettings { OutputDirectory = @"N:\private\reddit" }, brokenItem);
        Assert.EndsWith(".jpg", dest);
        Assert.DoesNotContain('?', dest);
        Assert.DoesNotContain('\uD83D', dest);
    }

    [Fact]
    public void DownloadHistoryStore_VersionMonotonicallyIncrementsOnMutations()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rmd_ver_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new DownloadHistoryStore(tempDir);
            var v0 = store.Version;

            var f1 = Path.Combine(tempDir, "a.jpg");
            File.WriteAllBytes(f1, [1, 2, 3]);
            store.MarkDownloaded("k1", f1, "sha1", 3);
            var v1 = store.Version;
            Assert.True(v1 > v0);

            store.RemoveRecordByPath(f1);
            var v2 = store.Version;
            Assert.True(v2 > v1);

            store.Clear();
            var v3 = store.Version;
            Assert.True(v3 > v2);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadBatch_GalleryItems_AlwaysPopulateOwnGalleryFolderEvenWithDuplicatesAndNeverLeaveEmptyFoldersOnFailure()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "RMD_GALFIX_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        byte[] sharedBytes = [0xFF, 0xD8, 0xFF, 0xE0, 10, 20, 30, 40, 50, 60, 70, 80];
        byte[] slide2Bytes = [0xFF, 0xD8, 0xFF, 0xE0, 11, 21, 31, 41, 51, 61, 71, 81];
        byte[] slide3Bytes = [0xFF, 0xD8, 0xFF, 0xE0, 12, 22, 32, 42, 52, 62, 72, 82];

        var port = GetFreePort();
        var prefix = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        using var srvCts = new CancellationTokenSource();
        var srvTask = Task.Run(async () =>
        {
            while (!srvCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { break; }
                var path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (path == "/broken.jpg")
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }

                var body = path switch
                {
                    "/shared.jpg" => sharedBytes,
                    "/slide2.jpg" => slide2Bytes,
                    _ => slide3Bytes
                };
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "image/jpeg";
                ctx.Response.ContentLength64 = body.Length;
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });

        try
        {
            var history = new DownloadHistoryStore(Path.Combine(tempRoot, "state"));
            using var downloader = new MediaDownloaderService(history, new ConstantHashVisualProcessor());

            var settings = new AppSettings
            {
                OutputDirectory = Path.Combine(tempRoot, "out"),
                FolderOrganization = FolderOrganization.BySubreddit,
                PutGalleriesInOwnFolder = true,
                SkipExisting = true,
                UseHistoryTracking = true,
                EnableContentHashDeduplication = true,
                EnablePerceptualDeduplication = true,
                UpgradeLowerResVisualDuplicates = true,
                MaxConcurrency = 2
            };

            // 1. Download a single image first (will seed SHA-256 and perceptual dHash in history)
            var singleOrig = new MediaItem
            {
                UniqueKey = "orig1_0",
                PostId = "orig1",
                Subreddit = "other",
                Author = "op1",
                PostTitle = "Original Single",
                PostPermalink = "https://reddit.com/r/other/comments/orig1/",
                Kind = MediaKind.Image,
                MediaUrl = prefix + "shared.jpg",
                FileExtension = ".jpg",
                SuggestedFileName = "orig1_Original Single.jpg"
            };
            await downloader.DownloadBatchAsync([singleOrig], settings);
            var singleOrigPath = FileNameHelper.BuildDestinationPath(settings, singleOrig);
            Assert.True(File.Exists(singleOrigPath));

            // 2. Also pre-seed a legacy broken history entry for gal1 slide 1 pointing to singleOrigPath
            history.MarkDownloaded("gal1_1_m1", singleOrigPath, "fakehash", sharedBytes.Length);

            // 3. Download a 3-slide gallery where slide 1 matches orig1 SHA-256 & legacy history,
            //    and slides 2 & 3 return identical perceptual dHash!
            var galSlides = new[]
            {
                new MediaItem
                {
                    UniqueKey = "gal1_1_m1", PostId = "gal1", Subreddit = "comics", Author = "artist",
                    PostTitle = "Complete Album", PostPermalink = "https://reddit.com/r/comics/comments/gal1/",
                    Kind = MediaKind.GalleryImage, MediaUrl = prefix + "shared.jpg",
                    GalleryIndex = 1, GalleryTotal = 3, FileExtension = ".jpg",
                    SuggestedFileName = "gal1_Complete Album_01.jpg"
                },
                new MediaItem
                {
                    UniqueKey = "gal1_2_m2", PostId = "gal1", Subreddit = "comics", Author = "artist",
                    PostTitle = "Complete Album", PostPermalink = "https://reddit.com/r/comics/comments/gal1/",
                    Kind = MediaKind.GalleryImage, MediaUrl = prefix + "slide2.jpg",
                    GalleryIndex = 2, GalleryTotal = 3, FileExtension = ".jpg",
                    SuggestedFileName = "gal1_Complete Album_02.jpg"
                },
                new MediaItem
                {
                    UniqueKey = "gal1_3_m3", PostId = "gal1", Subreddit = "comics", Author = "artist",
                    PostTitle = "Complete Album", PostPermalink = "https://reddit.com/r/comics/comments/gal1/",
                    Kind = MediaKind.GalleryImage, MediaUrl = prefix + "slide3.jpg",
                    GalleryIndex = 3, GalleryTotal = 3, FileExtension = ".jpg",
                    SuggestedFileName = "gal1_Complete Album_03.jpg"
                }
            };

            await downloader.DownloadBatchAsync(galSlides, settings);

            // ALL 3 images MUST be inside the gallery's own folder!
            foreach (var slide in galSlides)
            {
                var p = FileNameHelper.BuildDestinationPath(settings, slide);
                Assert.True(File.Exists(p), $"Expected gallery slide to exist in its gallery folder: {p}");
                Assert.True(new FileInfo(p).Length > 0);
            }

            // 4. A failing gallery download must NEVER leave an empty gallery folder behind on disk
            var brokenGal = new[]
            {
                new MediaItem
                {
                    UniqueKey = "badgal_1_x", PostId = "badgal", Subreddit = "comics", Author = "artist",
                    PostTitle = "Broken Gallery", PostPermalink = "https://reddit.com/r/comics/comments/badgal/",
                    Kind = MediaKind.GalleryImage, MediaUrl = prefix + "broken.jpg",
                    GalleryIndex = 1, GalleryTotal = 2, FileExtension = ".jpg",
                    SuggestedFileName = "badgal_Broken Gallery_01.jpg"
                },
                new MediaItem
                {
                    UniqueKey = "badgal_2_y", PostId = "badgal", Subreddit = "comics", Author = "artist",
                    PostTitle = "Broken Gallery", PostPermalink = "https://reddit.com/r/comics/comments/badgal/",
                    Kind = MediaKind.GalleryImage, MediaUrl = prefix + "broken.jpg",
                    GalleryIndex = 2, GalleryTotal = 2, FileExtension = ".jpg",
                    SuggestedFileName = "badgal_Broken Gallery_02.jpg"
                }
            };
            await downloader.DownloadBatchAsync(brokenGal, settings);
            var brokenFolder = Path.GetDirectoryName(FileNameHelper.BuildDestinationPath(settings, brokenGal[0]))!;
            Assert.False(Directory.Exists(brokenFolder));

            // 5. Even with PutGalleriesInOwnFolder = false, sibling slides of the SAME PostId must never self-dedup
            var looseSettings = settings.Clone();
            looseSettings.PutGalleriesInOwnFolder = false;
            var looseSiblings = new[]
            {
                new MediaItem
                {
                    UniqueKey = "sib9_1_a", PostId = "sib9", Subreddit = "loose", Author = "a",
                    PostTitle = "Burst", PostPermalink = "https://reddit.com/r/loose/comments/sib9/",
                    Kind = MediaKind.GalleryImage, MediaUrl = prefix + "slide2.jpg",
                    GalleryIndex = 1, GalleryTotal = 2, FileExtension = ".jpg",
                    SuggestedFileName = "sib9_Burst_01.jpg"
                },
                new MediaItem
                {
                    UniqueKey = "sib9_2_b", PostId = "sib9", Subreddit = "loose", Author = "a",
                    PostTitle = "Burst", PostPermalink = "https://reddit.com/r/loose/comments/sib9/",
                    Kind = MediaKind.GalleryImage, MediaUrl = prefix + "slide3.jpg",
                    GalleryIndex = 2, GalleryTotal = 2, FileExtension = ".jpg",
                    SuggestedFileName = "sib9_Burst_02.jpg"
                }
            };
            var freshHistory = new DownloadHistoryStore(Path.Combine(tempRoot, "state_loose"));
            using var looseDownloader = new MediaDownloaderService(freshHistory, new ConstantHashVisualProcessor());
            await looseDownloader.DownloadBatchAsync(looseSiblings, looseSettings);
            Assert.True(File.Exists(FileNameHelper.BuildDestinationPath(looseSettings, looseSiblings[0])));
            Assert.True(File.Exists(FileNameHelper.BuildDestinationPath(looseSettings, looseSiblings[1])));
        }
        finally
        {
            srvCts.Cancel();
            listener.Stop();
            try { await srvTask; } catch { }
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private sealed class ConstantHashVisualProcessor : IImageProcessor
    {
        public Task<ImageAnalysisResult?> AnalyzeImageAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult<ImageAnalysisResult?>(new ImageAnalysisResult(0xAABB_CCDD_EEFF_0011UL, 1200, 1600));

        public Task<string?> ConvertWebpAsync(string sourceWebpPath, WebpConversionMode mode, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    [Fact]
    public void DownloadHistoryStore_LegacyJsonMigratesCleanlyToSqliteWal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "RMD_SQLITE_MIG_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var img1 = Path.Combine(tempDir, "img1.jpg");
            var img2 = Path.Combine(tempDir, "img2.png");
            File.WriteAllBytes(img1, [1, 2, 3]);
            File.WriteAllBytes(img2, [4, 5, 6]);

            // Write legacy history.json with both v1 string entry and v2/v3 full record (including high-bit ulong dHash)
            const ulong highBitHash = 0xF123_4567_89AB_CDEFUL;
            var legacyJson = $$"""
            {
              "legacy_v1_key": {{JsonSerializer.Serialize(img1)}},
              "post99_0": {
                "UniqueKey": "post99_0",
                "LocalPath": {{JsonSerializer.Serialize(img2)}},
                "Sha256": "deadbeef1234",
                "PerceptualHash": {{highBitHash}},
                "Width": 1920,
                "Height": 1080,
                "FileSize": 4096,
                "PostTitle": "Migrated High-Bit Hash",
                "Subreddit": "wallpapers",
                "Author": "alice",
                "Kind": "Image"
              }
            }
            """;
            File.WriteAllText(Path.Combine(tempDir, "history.json"), legacyJson);

            using (var migrated = new DownloadHistoryStore(tempDir))
            {
                Assert.Equal(2, migrated.Count);
                Assert.True(File.Exists(Path.Combine(tempDir, "history.db")));
                Assert.True(File.Exists(Path.Combine(tempDir, "history.json.migrated.bak")));
                Assert.True(migrated.TryFindExistingByHash("deadbeef1234", out var matchedPath));
                Assert.Equal(img2, matchedPath);
                Assert.True(migrated.TryFindVisualDuplicate(highBitHash, 4, out var vMatch));
                Assert.Equal("post99_0", vMatch!.UniqueKey);
                Assert.Equal(highBitHash, vMatch.PerceptualHash);
            }

            // Reopen fresh instance directly from history.db
            using var reopened = new DownloadHistoryStore(tempDir);
            Assert.Equal(2, reopened.Count);
            Assert.Equal(img1, reopened.TryGetSavedPath("legacy_v1_key"));
            Assert.True(reopened.TryFindVisualDuplicate(highBitHash ^ 0b101UL, 4, out var nearMatch));
            Assert.Equal("post99_0", nearMatch!.UniqueKey);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void DownloadHistoryStore_FiveBandDHashIndex_MatchesExactUpToDistance4AndRespectsExcludePostId()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "RMD_5BAND_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var dummyFile = Path.Combine(tempDir, "sample.jpg");
            File.WriteAllBytes(dummyFile, [1, 2, 3, 4]);

            using var store = new DownloadHistoryStore(tempDir);
            const ulong target = 0xABCD_1234_5678_90EFUL;

            // Seed 1,500 unrelated hashes first
            var rng = new Random(42);
            for (var i = 0; i < 1500; i++)
            {
                var h = ((ulong)(uint)rng.Next() << 32) | (uint)rng.Next();
                if (PerceptualHashHelper.HammingDistance(h, target) > 8)
                    store.MarkDownloaded($"noise{i}_0", dummyFile, null, 10, null, h, 100, 100);
            }

            store.MarkDownloaded("gal55_1_abc", dummyFile, "sha_t", 100, null, target, 1200, 900);

            // Flip 4 bits spread across 4 different bands (bits 1, 15, 29, 43) — 5th band stays untouched!
            ulong fourBitsFlipped = target ^ (1UL << 1) ^ (1UL << 15) ^ (1UL << 29) ^ (1UL << 43);
            Assert.Equal(4, PerceptualHashHelper.HammingDistance(target, fourBitsFlipped));

            Assert.True(store.TryFindVisualDuplicate(fourBitsFlipped, 4, out var match));
            Assert.Equal("gal55_1_abc", match!.UniqueKey);

            // Same PostId must be excluded when excludePostId is passed
            Assert.False(store.TryFindVisualDuplicate(fourBitsFlipped, 4, out _, excludePostId: "gal55"));

            // 5 bits flipped must NOT match threshold 4
            ulong fiveBitsFlipped = fourBitsFlipped ^ (1UL << 55);
            Assert.Equal(5, PerceptualHashHelper.HammingDistance(target, fiveBitsFlipped));
            Assert.False(store.TryFindVisualDuplicate(fiveBitsFlipped, 4, out _));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void FileNameHelper_DeleteEmptySubfolders_RemovesEmptyFoldersOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "RMD_EMPTYCLEAN_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var emptyGal = Path.Combine(root, "r_pics", "gal1_Empty");
            var nonEmptyGal = Path.Combine(root, "r_pics", "gal2_Full");
            var totallyEmptySub = Path.Combine(root, "r_empty", "nested_empty");
            Directory.CreateDirectory(emptyGal);
            Directory.CreateDirectory(nonEmptyGal);
            Directory.CreateDirectory(totallyEmptySub);

            var keptFile = Path.Combine(nonEmptyGal, "01.jpg");
            File.WriteAllBytes(keptFile, [1, 2, 3]);

            var removed = FileNameHelper.DeleteEmptySubfolders(root);

            Assert.Equal(3, removed); // gal1_Empty + nested_empty + r_empty
            Assert.True(Directory.Exists(root));
            Assert.True(File.Exists(keptFile));
            Assert.False(Directory.Exists(emptyGal));
            Assert.False(Directory.Exists(Path.Combine(root, "r_empty")));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task WatchlistStore_CachedLoadAndAsyncSave_PersistsCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "RMD_WLASYNC_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new WatchlistStore(tempDir);
            var entry = new WatchlistEntry
            {
                SourceMode = SourceMode.Subreddit,
                Target = "wallpapers",
                Sort = RedditSort.Top,
                Limit = 250,
                Enabled = true
            };
            await store.SaveAsync([entry]);

            var cached = store.Load();
            Assert.Single(cached);
            Assert.Equal(RedditSort.Top, cached[0].Sort);
            Assert.Equal(250, cached[0].Limit);

            // Reopen a brand-new WatchlistStore instance from disk
            var fresh = new WatchlistStore(tempDir).Load();
            Assert.Single(fresh);
            Assert.Equal("wallpapers", fresh[0].Target);
            Assert.Equal(RedditSort.Top, fresh[0].Sort);
            Assert.Equal(250, fresh[0].Limit);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ViewerViewportMath_FitAndRotationSwapBoundsCleanlyWithoutClipping()
    {
        // 4000x2000 landscape photo in a 1000x800 stage
        Assert.Equal(0.25, ViewerViewportMath.ComputeFitScale(4000, 2000, 1000, 800, 0, ViewerFitMode.FitScreen), 5);
        Assert.Equal(1.0, ViewerViewportMath.ComputeFitScale(4000, 2000, 1000, 800, 0, ViewerFitMode.ActualPixels), 5);
        Assert.Equal(0.25, ViewerViewportMath.ComputeFitScale(4000, 2000, 1000, 800, 0, ViewerFitMode.FitWidth), 5);
        Assert.Equal(0.40, ViewerViewportMath.ComputeFitScale(4000, 2000, 1000, 800, 0, ViewerFitMode.FitHeight), 5);

        // Rotated 90° -> effective dimensions become 2000x4000; FitScreen must fit height (800 / 4000 = 0.20)
        Assert.Equal(0.20, ViewerViewportMath.ComputeFitScale(4000, 2000, 1000, 800, 90, ViewerFitMode.FitScreen), 5);
        Assert.Equal(0.20, ViewerViewportMath.ComputeFitScale(4000, 2000, 1000, 800, 270, ViewerFitMode.FitScreen), 5);
        Assert.Equal(0.50, ViewerViewportMath.ComputeFitScale(4000, 2000, 1000, 800, 90, ViewerFitMode.FitWidth), 5);
    }

    [Fact]
    public void ViewerViewportMath_ZoomToCursor_KeepsPointUnderCursorStationaryAndClampsPan()
    {
        // Stage 1000x800 (center 500,400), cursor at (700, 300) => offset (+200, -100) from center
        var (scale, panX, panY) = ViewerViewportMath.ComputeZoomToPoint(
            currentScale: 1.0, targetScale: 2.0,
            panX: 0, panY: 0,
            cursorX: 700, cursorY: 300,
            stageWidth: 1000, stageHeight: 800);

        Assert.Equal(2.0, scale, 5);
        Assert.Equal(-200.0, panX, 5);
        Assert.Equal(100.0, panY, 5);

        // Verify clamping: 1000x600 image at scale 2.0 => 2000x1200 in 1000x800 stage
        // Max pan X = (2000 - 1000)/2 = 500; Max pan Y = (1200 - 800)/2 = 200
        var (clampedX, clampedY) = ViewerViewportMath.ClampPan(999, -999, 1000, 600, 0, 2.0, 1000, 800);
        Assert.Equal(500.0, clampedX, 5);
        Assert.Equal(-200.0, clampedY, 5);

        // When image fits inside stage, pan snaps cleanly to 0
        var (zeroX, zeroY) = ViewerViewportMath.ClampPan(150, -150, 800, 600, 0, 0.5, 1000, 800);
        Assert.Equal(0.0, zeroX, 5);
        Assert.Equal(0.0, zeroY, 5);
    }

    [Fact]
    public void ViewerViewportMath_MinimapExifAndFilmstripWindow_BehaveAccurately()
    {
        // Minimap hidden when image fits stage
        var hidden = ViewerViewportMath.ComputeMinimapRect(0, 0, 800, 600, 0, 1.0, 1000, 800, 144, 108);
        Assert.False(hidden.IsVisible);

        // Minimap visible and centered when zoomed 2x (1600x1200 in 800x600 stage -> 50% viewport centered)
        var centered = ViewerViewportMath.ComputeMinimapRect(0, 0, 800, 600, 0, 2.0, 800, 600, 160, 120);
        Assert.True(centered.IsVisible);
        Assert.Equal(80.0, centered.Width, 5);
        Assert.Equal(60.0, centered.Height, 5);
        Assert.Equal(40.0, centered.Left, 5);
        Assert.Equal(30.0, centered.Top, 5);

        // EXIF orientations 1..8 (Flip first, then Rotate CW)
        Assert.True(ViewerViewportMath.ResolveExifTransform(1).IsIdentity);
        Assert.Equal(new ExifOrientationTransform(90, false, false), ViewerViewportMath.ResolveExifTransform(6));
        Assert.Equal(new ExifOrientationTransform(270, false, false), ViewerViewportMath.ResolveExifTransform(8));
        Assert.Equal(new ExifOrientationTransform(270, true, false), ViewerViewportMath.ResolveExifTransform(5));
        Assert.Equal(new ExifOrientationTransform(90, true, false), ViewerViewportMath.ResolveExifTransform(7));

        // Supported extensions include modern WIC & video formats
        Assert.True(ViewerViewportMath.IsSupportedLocalImageExtension(".avif"));
        Assert.True(ViewerViewportMath.IsSupportedLocalImageExtension(".heic"));
        Assert.True(ViewerViewportMath.IsSupportedLocalImageExtension(".jfif"));
        Assert.True(ViewerViewportMath.IsSupportedLocalVideoExtension(".mkv"));
        Assert.False(ViewerViewportMath.IsSupportedLocalImageExtension(".mp4"));

        // Bounded filmstrip window around index
        Assert.Equal((0, 9), ViewerViewportMath.GetFilmstripWindowRange(10, 5, 35));
        Assert.Equal((0, 34), ViewerViewportMath.GetFilmstripWindowRange(500, 3, 35));
        Assert.Equal((465, 499), ViewerViewportMath.GetFilmstripWindowRange(500, 498, 35));
        Assert.Equal((83, 117), ViewerViewportMath.GetFilmstripWindowRange(500, 100, 35));

        // AppSettings viewer preferences round-trip in Clone()
        var settings = new AppSettings
        {
            OpenMediaInBuiltInViewer = false,
            ViewerWindowWidth = 1400,
            ViewerWindowHeight = 900,
            ViewerVolume = 0.42,
            ViewerMuted = true,
            ViewerSlideshowSeconds = 8,
            ViewerShowFilmstripForAll = true
        };
        var clone = settings.Clone();
        Assert.False(clone.OpenMediaInBuiltInViewer);
        Assert.Equal(1400, clone.ViewerWindowWidth);
        Assert.Equal(0.42, clone.ViewerVolume);
        Assert.True(clone.ViewerMuted);
        Assert.Equal(8, clone.ViewerSlideshowSeconds);
        Assert.True(clone.ViewerShowFilmstripForAll);
    }

    private static async Task RunFfmpegAsync(string ffmpeg, string[] args)
    {
        var psi = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, err);
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private sealed class StubVisualProcessor : IImageProcessor
    {
        public Task<ImageAnalysisResult?> AnalyzeImageAsync(string filePath, CancellationToken ct = default)
        {
            // All three return nearly identical dHash (1 bit diff), differing only in resolution
            if (filePath.Contains("MedRes"))
                return Task.FromResult<ImageAnalysisResult?>(new ImageAnalysisResult(0x1234_5678_9ABC_DEF0UL, 800, 600));
            if (filePath.Contains("LowRes"))
                return Task.FromResult<ImageAnalysisResult?>(new ImageAnalysisResult(0x1234_5678_9ABC_DEF1UL, 640, 480));
            return Task.FromResult<ImageAnalysisResult?>(new ImageAnalysisResult(0x1234_5678_9ABC_DEF0UL, 1920, 1080));
        }

        public Task<string?> ConvertWebpAsync(string sourceWebpPath, WebpConversionMode mode, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
