using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.Web;

/// <summary>
/// Embedded & standalone ASP.NET Core Kestrel host serving the unified Web UI,
/// authenticated REST API, Range media streaming, thumbnails, and live SSE sync stream.
/// </summary>
public sealed class WebUiHost : IAsyncDisposable
{
    private const string SessionCookieName = "rmd_session";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IWebAppBridge _bridge;
    private readonly WebThumbnailCache _thumbCache;
    private readonly ConcurrentDictionary<Guid, Channel<string>> _sseClients = new();
    private readonly ConcurrentDictionary<string, List<long>> _failedLoginAttempts = new(StringComparer.OrdinalIgnoreCase);

    private WebApplication? _app;
    private string _bindAddress = "0.0.0.0";
    private int _port = 8742;

    public bool IsRunning => _app is not null;
    public int ActualPort { get; private set; }
    public string BindAddress => _bindAddress;

    public WebUiHost(IWebAppBridge bridge)
    {
        _bridge = bridge;
        _thumbCache = new WebThumbnailCache(() => _bridge.GetSettings().FfmpegPath);
        _bridge.EventPublished += OnBridgeEvent;
    }

    public IReadOnlyList<string> GetAccessibleUrls()
    {
        var port = ActualPort > 0 ? ActualPort : _port;
        var urls = new List<string> { $"http://localhost:{port}" };

        if (_bindAddress is "0.0.0.0" or "*" or "::")
        {
            foreach (var ip in GetLanIpv4Addresses())
                urls.Add($"http://{ip}:{port}");
        }
        else if (_bindAddress is not "127.0.0.1" and not "localhost")
        {
            urls.Add($"http://{_bindAddress}:{port}");
        }

        return urls;
    }

    public async Task StartAsync(string bindAddress, int port, bool quietLogging = true, CancellationToken ct = default)
    {
        await StopAsync();

        _bindAddress = string.IsNullOrWhiteSpace(bindAddress) ? "0.0.0.0" : bindAddress.Trim();
        _port = Math.Clamp(port, 0, 65535);

        // Ensure a persistent session secret exists
        var s = _bridge.GetSettings();
        if (string.IsNullOrWhiteSpace(s.WebUiSessionSecret))
        {
            s.WebUiSessionSecret = WebAuthHelper.GenerateSessionSecret();
            _bridge.ApplySettings(s);
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (!quietLogging)
        {
            builder.Logging.AddSimpleConsole(o =>
            {
                o.SingleLine = true;
                o.TimestampFormat = "[HH:mm:ss] ";
            });
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
        }

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            var ip = ResolveBindIp(_bindAddress);
            kestrel.Listen(ip, _port);
        });

        var app = builder.Build();
        ConfigureMiddlewareAndRoutes(app);

        await app.StartAsync(ct);
        _app = app;

        // Capture actual port (essential when port == 0 in automated tests!)
        var firstUrl = app.Urls.FirstOrDefault();
        if (firstUrl is not null && Uri.TryCreate(firstUrl, UriKind.Absolute, out var uri))
            ActualPort = uri.Port;
        else
            ActualPort = _port;
    }

    public async Task StopAsync()
    {
        foreach (var ch in _sseClients.Values)
            ch.Writer.TryComplete();
        _sseClients.Clear();

        var app = _app;
        _app = null;
        ActualPort = 0;

        if (app is not null)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await app.StopAsync(stopCts.Token);
            }
            catch { }
            try { await app.DisposeAsync(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _bridge.EventPublished -= OnBridgeEvent;
        await StopAsync();
        _thumbCache.Dispose();
    }

    private void OnBridgeEvent(WebBridgeEvent evt)
    {
        if (_sseClients.IsEmpty)
            return;

        var payload = JsonSerializer.Serialize(new
        {
            type = evt.Type,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            data = evt.Payload
        }, JsonOptions);

        foreach (var ch in _sseClients.Values)
            ch.Writer.TryWrite(payload);
    }

    // --- Routing & Auth Middleware ---

    private void ConfigureMiddlewareAndRoutes(WebApplication app)
    {
        // Security headers
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });

        // Auth gate for all /api/* (except auth bootstrap/login) and /media/*
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "/";
            var requiresAuth =
                (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) &&
                 !path.Equals("/api/auth/status", StringComparison.OrdinalIgnoreCase) &&
                 !path.Equals("/api/auth/setup", StringComparison.OrdinalIgnoreCase) &&
                 !path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase)) ||
                path.StartsWith("/media/", StringComparison.OrdinalIgnoreCase);

            if (requiresAuth && !IsAuthenticated(ctx))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(new { error = "Authentication required." }, JsonOptions);
                return;
            }

            await next();
        });

        // --- Embedded Static PWA Assets ---
        app.MapGet("/", () => ServeEmbeddedAsset("index.html", "text/html; charset=utf-8"));
        app.MapGet("/app.css", () => ServeEmbeddedAsset("app.css", "text/css; charset=utf-8"));
        app.MapGet("/app.js", () => ServeEmbeddedAsset("app.js", "application/javascript; charset=utf-8"));
        app.MapGet("/manifest.json", () => ServeEmbeddedAsset("manifest.json", "application/manifest+json; charset=utf-8"));
        app.MapGet("/icon.svg", () => ServeEmbeddedAsset("icon.svg", "image/svg+xml; charset=utf-8"));

        // --- Authentication Endpoints ---
        app.MapGet("/api/auth/status", (HttpContext ctx) =>
        {
            var s = _bridge.GetSettings();
            var authed = IsAuthenticated(ctx);
            return Results.Json(new
            {
                configured = s.HasWebUiCredentials,
                authenticated = authed,
                username = authed ? s.WebUiUsername : null,
                mode = _bridge.HostMode,
                version = _bridge.AppVersion
            }, JsonOptions);
        });

        app.MapPost("/api/auth/setup", async (HttpContext ctx) =>
        {
            var s = _bridge.GetSettings();
            if (s.HasWebUiCredentials)
                return Results.Json(new { error = "Account is already configured. Please sign in." }, JsonOptions, statusCode: 409);

            var body = await ReadJsonAsync<AuthRequest>(ctx);
            if (body is null || string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrEmpty(body.Password))
                return Results.Json(new { error = "Username and password are required." }, JsonOptions, statusCode: 400);

            if (body.Username.Trim().Length < 2 || body.Password.Length < 4)
                return Results.Json(new { error = "Username must be at least 2 characters and password at least 4 characters." }, JsonOptions, statusCode: 400);

            s.WebUiUsername = body.Username.Trim();
            s.WebUiPasswordHash = WebAuthHelper.HashPassword(body.Password);
            if (string.IsNullOrWhiteSpace(s.WebUiSessionSecret))
                s.WebUiSessionSecret = WebAuthHelper.GenerateSessionSecret();

            _bridge.ApplySettings(s);
            IssueSessionCookie(ctx, s.WebUiUsername, s.WebUiSessionSecret);

            return Results.Json(new { ok = true, username = s.WebUiUsername }, JsonOptions);
        });

        app.MapPost("/api/auth/login", async (HttpContext ctx) =>
        {
            var remoteIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (IsRateLimited(remoteIp))
                return Results.Json(new { error = "Too many failed login attempts. Try again in 1 minute." }, JsonOptions, statusCode: 429);

            var s = _bridge.GetSettings();
            if (!s.HasWebUiCredentials)
                return Results.Json(new { error = "Web UI account has not been created yet." }, JsonOptions, statusCode: 400);

            var body = await ReadJsonAsync<AuthRequest>(ctx);
            if (body is null ||
                !string.Equals(body.Username?.Trim(), s.WebUiUsername, StringComparison.OrdinalIgnoreCase) ||
                !WebAuthHelper.VerifyPassword(body.Password, s.WebUiPasswordHash))
            {
                RecordFailedLogin(remoteIp);
                return Results.Json(new { error = "Invalid username or password." }, JsonOptions, statusCode: 401);
            }

            ClearFailedLogins(remoteIp);
            if (string.IsNullOrWhiteSpace(s.WebUiSessionSecret))
            {
                s.WebUiSessionSecret = WebAuthHelper.GenerateSessionSecret();
                _bridge.ApplySettings(s);
            }

            IssueSessionCookie(ctx, s.WebUiUsername, s.WebUiSessionSecret);
            return Results.Json(new { ok = true, username = s.WebUiUsername }, JsonOptions);
        });

        app.MapPost("/api/auth/logout", (HttpContext ctx) =>
        {
            ctx.Response.Cookies.Delete(SessionCookieName, new CookieOptions { Path = "/" });
            return Results.Json(new { ok = true }, JsonOptions);
        });

        app.MapPost("/api/auth/change-password", async (HttpContext ctx) =>
        {
            var body = await ReadJsonAsync<ChangePasswordRequest>(ctx);
            var s = _bridge.GetSettings();
            if (body is null || string.IsNullOrEmpty(body.CurrentPassword) || string.IsNullOrEmpty(body.NewPassword))
                return Results.Json(new { error = "Current and new password are required." }, JsonOptions, statusCode: 400);

            if (!WebAuthHelper.VerifyPassword(body.CurrentPassword, s.WebUiPasswordHash))
                return Results.Json(new { error = "Current password is incorrect." }, JsonOptions, statusCode: 401);

            if (body.NewPassword.Length < 4)
                return Results.Json(new { error = "New password must be at least 4 characters." }, JsonOptions, statusCode: 400);

            if (!string.IsNullOrWhiteSpace(body.NewUsername) && body.NewUsername.Trim().Length >= 2)
                s.WebUiUsername = body.NewUsername.Trim();

            s.WebUiPasswordHash = WebAuthHelper.HashPassword(body.NewPassword);
            s.WebUiSessionSecret = WebAuthHelper.GenerateSessionSecret(); // Rotate secret to invalidate old sessions
            _bridge.ApplySettings(s);
            IssueSessionCookie(ctx, s.WebUiUsername, s.WebUiSessionSecret);

            return Results.Json(new { ok = true, username = s.WebUiUsername }, JsonOptions);
        });

        // --- Live Real-Time SSE Event Stream (Desktop <-> Web Sync!) ---
        app.MapGet("/api/events", async (HttpContext ctx) =>
        {
            ctx.Response.Headers["Content-Type"] = "text/event-stream; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-cache";
            ctx.Response.Headers["Connection"] = "keep-alive";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            var clientId = Guid.NewGuid();
            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(128)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true
            });
            _sseClients[clientId] = channel;

            try
            {
                // Push initial hello + status immediately
                await ctx.Response.WriteAsync($"data: {{\"type\":\"hello\",\"ts\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}}}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

                var ct = ctx.RequestAborted;
                while (!ct.IsCancellationRequested)
                {
                    using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    keepaliveCts.CancelAfter(TimeSpan.FromSeconds(20));

                    try
                    {
                        if (await channel.Reader.WaitToReadAsync(keepaliveCts.Token))
                        {
                            while (channel.Reader.TryRead(out var json))
                            {
                                await ctx.Response.WriteAsync($"data: {json}\n\n", ct);
                            }
                            await ctx.Response.Body.FlushAsync(ct);
                        }
                        else
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await ctx.Response.WriteAsync(": keepalive\n\n", ct);
                        await ctx.Response.Body.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Client disconnected cleanly
            }
            finally
            {
                _sseClients.TryRemove(clientId, out _);
            }
        });

        // --- Status, Queue & Downloader Endpoints ---
        app.MapGet("/api/status", () => Results.Json(_bridge.GetStatus(), JsonOptions));
        app.MapGet("/api/logs", () => Results.Json(new { logs = _bridge.GetLogs() }, JsonOptions));
        app.MapGet("/api/queue", () => Results.Json(new { items = _bridge.GetQueueSnapshot(), status = _bridge.GetStatus() }, JsonOptions));

        app.MapPost("/api/queue/urls", async (HttpContext ctx) =>
        {
            var req = await ReadJsonAsync<UrlsSubmitRequest>(ctx);
            if (req is null) return Results.BadRequest(new { error = "Invalid request." });
            var res = await _bridge.SubmitUrlsAsync(req.Urls ?? string.Empty, req.Limit ?? 50, req.Unlimited, req.DownloadImmediately);
            return Results.Json(res, JsonOptions, statusCode: res.Success ? 200 : 400);
        });

        app.MapPost("/api/queue/subreddit", async (HttpContext ctx) =>
        {
            var req = await ReadJsonAsync<SubredditSubmitRequest>(ctx);
            if (req is null) return Results.BadRequest(new { error = "Invalid request." });
            var res = await _bridge.SubmitSubredditAsync(
                req.Subreddit ?? string.Empty, req.SearchQuery, req.Sort, req.Timeframe,
                req.Limit ?? 50, req.Unlimited, req.DeepSweep, req.DownloadImmediately);
            return Results.Json(res, JsonOptions, statusCode: res.Success ? 200 : 400);
        });

        app.MapPost("/api/queue/user", async (HttpContext ctx) =>
        {
            var req = await ReadJsonAsync<UserSubmitRequest>(ctx);
            if (req is null) return Results.BadRequest(new { error = "Invalid request." });
            var res = await _bridge.SubmitUserAsync(
                req.Username ?? string.Empty, req.Sort, req.Timeframe,
                req.Limit ?? 50, req.Unlimited, req.DeepSweep, req.DownloadImmediately);
            return Results.Json(res, JsonOptions, statusCode: res.Success ? 200 : 400);
        });

        app.MapPost("/api/queue/download", async () =>
        {
            var res = await _bridge.StartDownloadSelectedAsync();
            return Results.Json(res, JsonOptions, statusCode: res.Success ? 200 : 400);
        });

        app.MapPost("/api/queue/retry", async () =>
        {
            var res = await _bridge.RetryFailedAsync();
            return Results.Json(res, JsonOptions, statusCode: res.Success ? 200 : 400);
        });

        app.MapPost("/api/queue/pause", () => { _bridge.TogglePauseResume(); return Results.Json(new { ok = true }, JsonOptions); });
        app.MapPost("/api/queue/cancel", () => { _bridge.CancelOperation(); return Results.Json(new { ok = true }, JsonOptions); });
        app.MapPost("/api/queue/clear-completed", () => { _bridge.ClearCompleted(); return Results.Json(new { ok = true }, JsonOptions); });
        app.MapPost("/api/queue/clear-failed", () => { _bridge.ClearFailed(); return Results.Json(new { ok = true }, JsonOptions); });
        app.MapPost("/api/queue/clear", () => { _bridge.ClearQueue(); return Results.Json(new { ok = true }, JsonOptions); });

        app.MapPost("/api/queue/select-all", async (HttpContext ctx) =>
        {
            var req = await ReadJsonAsync<SelectToggleRequest>(ctx);
            _bridge.SetAllQueueSelected(req?.Selected ?? true);
            return Results.Json(new { ok = true }, JsonOptions);
        });

        app.MapPatch("/api/queue/{key}/select", async (string key, HttpContext ctx) =>
        {
            var req = await ReadJsonAsync<SelectToggleRequest>(ctx);
            _bridge.SetQueueItemSelected(Uri.UnescapeDataString(key), req?.Selected ?? true);
            return Results.Json(new { ok = true }, JsonOptions);
        });

        app.MapDelete("/api/queue/{key}", (string key) =>
        {
            _bridge.RemoveQueueItem(Uri.UnescapeDataString(key));
            return Results.Json(new { ok = true }, JsonOptions);
        });

        // --- Offline Library & Paginated Search ---
        app.MapGet("/api/library/subreddits", () =>
        {
            var records = _bridge.HistoryStore.GetLibraryRecords();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            foreach (var r in records)
            {
                var sub = string.IsNullOrWhiteSpace(r.Subreddit) ? "saved" : r.Subreddit;
                counts[sub] = counts.TryGetValue(sub, out var c) ? c + 1 : 1;
                if (r.FileSize > 0) totalBytes += r.FileSize;
            }

            var list = counts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new { name = kv.Key, count = kv.Value })
                .ToList();

            return Results.Json(new { total = records.Count, totalBytes, subreddits = list }, JsonOptions);
        });

        app.MapGet("/api/library", (HttpContext ctx) =>
        {
            var q = ctx.Request.Query["q"].ToString().Trim();
            var sub = ctx.Request.Query["sub"].ToString().Trim();
            var kind = ctx.Request.Query["kind"].ToString().Trim();
            var sort = ctx.Request.Query["sort"].ToString().Trim().ToLowerInvariant();
            var offset = int.TryParse(ctx.Request.Query["offset"], out var o) ? Math.Max(0, o) : 0;
            var limit = int.TryParse(ctx.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 200) : 60;

            IEnumerable<HistoryRecord> query = _bridge.HistoryStore.GetLibraryRecords();

            if (!string.IsNullOrWhiteSpace(sub) && !sub.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                var targetSub = sub.StartsWith("r/", StringComparison.OrdinalIgnoreCase) ? sub[2..] : sub;
                query = query.Where(r =>
                    string.Equals(string.IsNullOrWhiteSpace(r.Subreddit) ? "saved" : r.Subreddit, targetSub, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(kind) && !kind.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                query = kind.ToLowerInvariant() switch
                {
                    "images" => query.Where(r => r.Kind is MediaKind.Image or MediaKind.GalleryImage),
                    "galleries" => query.Where(r => r.Kind == MediaKind.GalleryImage),
                    "videos" => query.Where(r => r.Kind is MediaKind.Video or MediaKind.Gif),
                    _ => query
                };
            }

            if (!string.IsNullOrWhiteSpace(q))
            {
                query = query.Where(r =>
                    r.PostTitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Subreddit.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(r.LocalPath).Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            query = sort switch
            {
                "oldest" => query.OrderBy(r => r.DownloadedUtc),
                "largest" => query.OrderByDescending(r => r.FileSize),
                "title" => query.OrderBy(r => r.PostTitle, StringComparer.OrdinalIgnoreCase),
                _ => query.OrderByDescending(r => r.DownloadedUtc)
            };

            var filtered = query.ToList();
            var page = filtered.Skip(offset).Take(limit).Select(r =>
            {
                var ext = Path.GetExtension(r.LocalPath).ToLowerInvariant();
                var isVideo = r.Kind == MediaKind.Video || ViewerViewportMath.IsSupportedLocalVideoExtension(ext);
                var folderName = Path.GetFileName(Path.GetDirectoryName(r.LocalPath) ?? string.Empty);
                return new
                {
                    uniqueKey = r.UniqueKey,
                    title = string.IsNullOrWhiteSpace(r.PostTitle) ? Path.GetFileNameWithoutExtension(r.LocalPath) : r.PostTitle,
                    subreddit = string.IsNullOrWhiteSpace(r.Subreddit) ? "saved" : r.Subreddit,
                    author = string.IsNullOrWhiteSpace(r.Author) ? "unknown" : r.Author,
                    permalink = r.PostPermalink,
                    kind = r.Kind.ToString(),
                    isVideo,
                    isGif = ext == ".gif",
                    ext = ext.TrimStart('.').ToUpperInvariant(),
                    fileName = Path.GetFileName(r.LocalPath),
                    folderName,
                    width = r.Width,
                    height = r.Height,
                    fileSize = r.FileSize,
                    fileSizeFormatted = FileNameHelper.FormatBytes(r.FileSize),
                    downloadedUtc = r.DownloadedUtc,
                    fileUrl = $"/media/file/{Uri.EscapeDataString(r.UniqueKey)}",
                    thumbUrl = $"/media/thumb/{Uri.EscapeDataString(r.UniqueKey)}"
                };
            }).ToList();

            return Results.Json(new
            {
                total = filtered.Count,
                offset,
                limit,
                hasMore = offset + page.Count < filtered.Count,
                items = page
            }, JsonOptions);
        });

        app.MapDelete("/api/library/{key}", async (string key) =>
        {
            var res = await _bridge.DeleteLibraryItemAsync(Uri.UnescapeDataString(key));
            return Results.Json(res, JsonOptions, statusCode: res.Success ? 200 : 400);
        });

        // --- Secure Indexed Media Streaming (HTTP Range + Cached Thumbnails) ---
        app.MapGet("/media/file/{key}", (string key, HttpContext ctx) =>
        {
            var filePath = ResolveIndexedFilePath(Uri.UnescapeDataString(key));
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return Results.NotFound();

            var ext = Path.GetExtension(filePath);
            var mime = WebThumbnailCache.GetMimeType(ext);
            ctx.Response.Headers["Cache-Control"] = "private, max-age=3600";
            return Results.File(filePath, contentType: mime, enableRangeProcessing: true);
        });

        app.MapGet("/media/thumb/{key}", async (string key, HttpContext ctx) =>
        {
            var filePath = ResolveIndexedFilePath(Uri.UnescapeDataString(key));
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return Results.NotFound();

            var thumb = await _thumbCache.GetOrCreateThumbnailAsync(filePath, ctx.RequestAborted);
            if (thumb is null)
                return Results.NotFound();

            ctx.Response.Headers["Cache-Control"] = "private, max-age=86400";
            return Results.File(thumb.Value.FilePath, contentType: thumb.Value.ContentType, enableRangeProcessing: false);
        });

        // --- Watchlist CRUD + Sync ---
        app.MapGet("/api/watchlist", () => Results.Json(new { entries = _bridge.GetWatchlist() }, JsonOptions));

        app.MapPost("/api/watchlist", async (HttpContext ctx) =>
        {
            var req = await ReadJsonAsync<WatchlistUpsertRequest>(ctx);
            if (req is null || string.IsNullOrWhiteSpace(req.Target))
                return Results.Json(new { error = "Target subreddit or username is required." }, JsonOptions, statusCode: 400);

            var cleanTarget = req.SourceMode == SourceMode.User
                ? RedditUrlParser.NormalizeUsername(req.Target)
                : RedditUrlParser.NormalizeSubreddit(req.Target);
            if (string.IsNullOrWhiteSpace(cleanTarget))
                return Results.Json(new { error = "Invalid subreddit or username." }, JsonOptions, statusCode: 400);

            var entries = _bridge.GetWatchlist().ToList();
            if (entries.Any(e => e.SourceMode == req.SourceMode && string.Equals(e.Target, cleanTarget, StringComparison.OrdinalIgnoreCase)))
                return Results.Json(new { error = "Already on your Watchlist." }, JsonOptions, statusCode: 409);

            var created = new WatchlistEntry
            {
                SourceMode = req.SourceMode,
                Target = cleanTarget,
                Sort = req.Sort,
                Timeframe = req.Timeframe,
                Limit = req.IsUnlimited ? 0 : Math.Clamp(req.Limit, 1, 100000),
                IsUnlimited = req.IsUnlimited,
                DeepSweep = req.DeepSweep,
                Enabled = req.Enabled ?? true
            };
            entries.Add(created);
            await _bridge.SaveWatchlistAsync(entries);
            return Results.Json(new { ok = true, entry = created }, JsonOptions);
        });

        app.MapPut("/api/watchlist/{id}", async (string id, HttpContext ctx) =>
        {
            var req = await ReadJsonAsync<WatchlistUpsertRequest>(ctx);
            if (req is null) return Results.BadRequest();

            var entries = _bridge.GetWatchlist().ToList();
            var existing = entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (existing is null) return Results.NotFound();

            existing.Sort = req.Sort;
            existing.Timeframe = req.Timeframe;
            existing.IsUnlimited = req.IsUnlimited;
            existing.Limit = req.IsUnlimited ? 0 : Math.Clamp(req.Limit, 1, 100000);
            existing.DeepSweep = req.DeepSweep;
            if (req.Enabled.HasValue) existing.Enabled = req.Enabled.Value;

            await _bridge.SaveWatchlistAsync(entries);
            return Results.Json(new { ok = true, entry = existing }, JsonOptions);
        });

        app.MapDelete("/api/watchlist/{id}", async (string id) =>
        {
            var entries = _bridge.GetWatchlist().ToList();
            var removed = entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return Results.NotFound();
            await _bridge.SaveWatchlistAsync(entries);
            return Results.Json(new { ok = true }, JsonOptions);
        });

        app.MapPost("/api/watchlist/sync", async (HttpContext ctx) =>
        {
            var entryId = ctx.Request.Query["id"].ToString();
            var res = await _bridge.SyncWatchlistAsync(string.IsNullOrWhiteSpace(entryId) ? null : entryId);
            return Results.Json(res, JsonOptions, statusCode: res.Success ? 200 : 400);
        });

        // --- Settings & Native Filesystem Path Browser ---
        app.MapGet("/api/settings", () =>
        {
            var s = _bridge.GetSettings();
            return Results.Json(new
            {
                outputDirectory = s.OutputDirectory,
                folderOrganization = s.FolderOrganization.ToString(),
                customPathTemplate = s.CustomPathTemplate,
                putGalleriesInOwnFolder = s.PutGalleriesInOwnFolder,
                groupUserDownloadsInUserFolder = s.GroupUserDownloadsInUserFolder,
                preservePostTimestamps = s.PreservePostTimestamps,
                maxConcurrency = s.MaxConcurrency,
                maxBandwidthKBps = s.MaxBandwidthKBps,
                skipExisting = s.SkipExisting,
                useHistoryTracking = s.UseHistoryTracking,
                enableContentHashDeduplication = s.EnableContentHashDeduplication,
                enablePerceptualDeduplication = s.EnablePerceptualDeduplication,
                upgradeLowerResVisualDuplicates = s.UpgradeLowerResVisualDuplicates,
                webpConversionMode = s.WebpConversionMode.ToString(),
                embedMp4Metadata = s.EmbedMp4Metadata,
                persistPendingQueue = s.PersistPendingQueue,
                autoRemoveFailedFromQueue = s.AutoRemoveFailedFromQueue,
                autoSyncWatchlistIntervalHours = s.AutoSyncWatchlistIntervalHours,
                enableExternalHostResolvers = s.EnableExternalHostResolvers,
                ffmpegPath = s.FfmpegPath,
                requestDelayMs = s.RequestDelayMs,
                includeImages = s.IncludeImages,
                includeGalleries = s.IncludeGalleries,
                includeVideos = s.IncludeVideos,
                nsfwFilter = s.NsfwFilter.ToString(),
                includeKeywords = s.IncludeKeywords,
                excludeKeywords = s.ExcludeKeywords,
                flairFilter = s.FlairFilter,
                minScore = s.MinScore,
                maxAgeDays = s.MaxAgeDays,
                minWidth = s.MinWidth,
                minHeight = s.MinHeight,
                orientationFilter = s.OrientationFilter.ToString(),
                webUiEnabled = s.WebUiEnabled,
                webUiBindAddress = s.WebUiBindAddress,
                webUiPort = s.WebUiPort,
                webUiUsername = s.WebUiUsername,
                accessibleUrls = GetAccessibleUrls()
            }, JsonOptions);
        });

        app.MapPut("/api/settings", async (HttpContext ctx) =>
        {
            var patch = await ReadJsonAsync<SettingsPatchRequest>(ctx);
            if (patch is null) return Results.BadRequest();

            var s = _bridge.GetSettings();
            if (!string.IsNullOrWhiteSpace(patch.OutputDirectory)) s.OutputDirectory = patch.OutputDirectory.Trim();
            if (patch.FolderOrganization.HasValue) s.FolderOrganization = patch.FolderOrganization.Value;
            if (!string.IsNullOrWhiteSpace(patch.CustomPathTemplate)) s.CustomPathTemplate = patch.CustomPathTemplate.Trim();
            if (patch.PutGalleriesInOwnFolder.HasValue) s.PutGalleriesInOwnFolder = patch.PutGalleriesInOwnFolder.Value;
            if (patch.GroupUserDownloadsInUserFolder.HasValue) s.GroupUserDownloadsInUserFolder = patch.GroupUserDownloadsInUserFolder.Value;
            if (patch.PreservePostTimestamps.HasValue) s.PreservePostTimestamps = patch.PreservePostTimestamps.Value;
            if (patch.MaxConcurrency.HasValue) s.MaxConcurrency = Math.Clamp(patch.MaxConcurrency.Value, 1, 8);
            if (patch.MaxBandwidthKBps.HasValue) s.MaxBandwidthKBps = Math.Clamp(patch.MaxBandwidthKBps.Value, 0, 1_000_000);
            if (patch.SkipExisting.HasValue) s.SkipExisting = patch.SkipExisting.Value;
            if (patch.UseHistoryTracking.HasValue) s.UseHistoryTracking = patch.UseHistoryTracking.Value;
            if (patch.EnableContentHashDeduplication.HasValue) s.EnableContentHashDeduplication = patch.EnableContentHashDeduplication.Value;
            if (patch.EnablePerceptualDeduplication.HasValue) s.EnablePerceptualDeduplication = patch.EnablePerceptualDeduplication.Value;
            if (patch.UpgradeLowerResVisualDuplicates.HasValue) s.UpgradeLowerResVisualDuplicates = patch.UpgradeLowerResVisualDuplicates.Value;
            if (patch.WebpConversionMode.HasValue) s.WebpConversionMode = patch.WebpConversionMode.Value;
            if (patch.EmbedMp4Metadata.HasValue) s.EmbedMp4Metadata = patch.EmbedMp4Metadata.Value;
            if (patch.PersistPendingQueue.HasValue) s.PersistPendingQueue = patch.PersistPendingQueue.Value;
            if (patch.AutoRemoveFailedFromQueue.HasValue) s.AutoRemoveFailedFromQueue = patch.AutoRemoveFailedFromQueue.Value;
            if (patch.AutoSyncWatchlistIntervalHours.HasValue) s.AutoSyncWatchlistIntervalHours = Math.Clamp(patch.AutoSyncWatchlistIntervalHours.Value, 0, 168);
            if (patch.EnableExternalHostResolvers.HasValue) s.EnableExternalHostResolvers = patch.EnableExternalHostResolvers.Value;
            if (patch.FfmpegPath is not null) s.FfmpegPath = patch.FfmpegPath.Trim();
            if (patch.RequestDelayMs.HasValue) s.RequestDelayMs = Math.Clamp(patch.RequestDelayMs.Value, 250, 10000);
            if (patch.IncludeImages.HasValue) s.IncludeImages = patch.IncludeImages.Value;
            if (patch.IncludeGalleries.HasValue) s.IncludeGalleries = patch.IncludeGalleries.Value;
            if (patch.IncludeVideos.HasValue) s.IncludeVideos = patch.IncludeVideos.Value;
            if (patch.NsfwFilter.HasValue) s.NsfwFilter = patch.NsfwFilter.Value;
            if (patch.IncludeKeywords is not null) s.IncludeKeywords = patch.IncludeKeywords;
            if (patch.ExcludeKeywords is not null) s.ExcludeKeywords = patch.ExcludeKeywords;
            if (patch.FlairFilter is not null) s.FlairFilter = patch.FlairFilter;
            if (patch.OrientationFilter.HasValue) s.OrientationFilter = patch.OrientationFilter.Value;

            _bridge.ApplySettings(s);
            return Results.Json(new { ok = true }, JsonOptions);
        });

        app.MapPost("/api/maintenance/clean-empty-folders", async () =>
        {
            var removed = await _bridge.CleanEmptyFoldersAsync();
            return Results.Json(new { ok = true, removed }, JsonOptions);
        });

        app.MapPost("/api/maintenance/prune-history", async () =>
        {
            var removed = await _bridge.PruneMissingHistoryAsync();
            return Results.Json(new { ok = true, removed }, JsonOptions);
        });

        // Native OS Filesystem Directory Browser (direct paths on Windows/Linux/macOS — no Docker volume pain!)
        app.MapGet("/api/fs/browse", (HttpContext ctx) =>
        {
            var rawPath = ctx.Request.Query["path"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                if (OperatingSystem.IsWindows())
                {
                    var drives = DriveInfo.GetDrives()
                        .Where(d => d.IsReady)
                        .Select(d => new
                        {
                            name = string.IsNullOrWhiteSpace(d.VolumeLabel) ? d.Name : $"{d.Name} ({d.VolumeLabel})",
                            path = d.RootDirectory.FullName,
                            kind = d.DriveType.ToString()
                        })
                        .ToList();
                    return Results.Json(new { current = "", parent = (string?)null, directories = drives }, JsonOptions);
                }

                rawPath = "/";
            }

            try
            {
                var full = Path.GetFullPath(rawPath);
                if (!Directory.Exists(full))
                    return Results.Json(new { error = $"Directory does not exist: {full}" }, JsonOptions, statusCode: 404);

                var parent = Directory.GetParent(full)?.FullName;
                var dirs = Directory.EnumerateDirectories(full)
                    .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                    .Take(400)
                    .Select(d => new { name = Path.GetFileName(d), path = d, kind = "Folder" })
                    .ToList();

                return Results.Json(new { current = full, parent, directories = dirs }, JsonOptions);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, JsonOptions, statusCode: 400);
            }
        });
    }

    // --- Helpers ---

    private string? ResolveIndexedFilePath(string uniqueKey)
    {
        var rec = _bridge.HistoryStore.TryGetRecordByKey(uniqueKey);
        if (rec is not null && !string.IsNullOrWhiteSpace(rec.LocalPath))
            return rec.LocalPath;

        return _bridge.TryResolveQueueFilePath(uniqueKey);
    }

    private bool IsAuthenticated(HttpContext ctx)
    {
        var s = _bridge.GetSettings();
        if (!s.HasWebUiCredentials || string.IsNullOrWhiteSpace(s.WebUiSessionSecret))
            return false;

        if (!ctx.Request.Cookies.TryGetValue(SessionCookieName, out var token))
            return false;

        return WebAuthHelper.ValidateSessionToken(token, s.WebUiUsername, s.WebUiSessionSecret, out _);
    }

    private static void IssueSessionCookie(HttpContext ctx, string username, string secret)
    {
        var exp = DateTimeOffset.UtcNow.AddDays(30);
        var token = WebAuthHelper.CreateSessionToken(username, secret, exp);
        ctx.Response.Cookies.Append(SessionCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = ctx.Request.IsHttps,
            Expires = exp,
            Path = "/"
        });
    }

    private bool IsRateLimited(string ip)
    {
        if (!_failedLoginAttempts.TryGetValue(ip, out var list))
            return false;

        var cutoff = Environment.TickCount64 - 60_000;
        lock (list)
        {
            list.RemoveAll(t => t < cutoff);
            return list.Count >= 8;
        }
    }

    private void RecordFailedLogin(string ip)
    {
        var list = _failedLoginAttempts.GetOrAdd(ip, _ => []);
        var now = Environment.TickCount64;
        lock (list)
        {
            list.RemoveAll(t => t < now - 60_000);
            list.Add(now);
        }
    }

    private void ClearFailedLogins(string ip) => _failedLoginAttempts.TryRemove(ip, out _);

    private static IResult ServeEmbeddedAsset(string fileName, string contentType)
    {
        var asm = Assembly.GetExecutingAssembly();
        var resourceName = $"RedditMediaDownloader.Web.Assets.{fileName}";
        using var stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
            return Results.NotFound($"Missing embedded asset: {fileName}");

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return Results.Bytes(ms.ToArray(), contentType);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpContext ctx)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, JsonOptions, ctx.RequestAborted);
        }
        catch
        {
            return default;
        }
    }

    private static IPAddress ResolveBindIp(string bindAddress)
    {
        if (bindAddress is "0.0.0.0" or "*")
            return IPAddress.Any;
        if (bindAddress is "::" or "[::]")
            return IPAddress.IPv6Any;
        if (bindAddress.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;

        return IPAddress.TryParse(bindAddress, out var parsed) ? parsed : IPAddress.Any;
    }

    private static IReadOnlyList<string> GetLanIpv4Addresses()
    {
        var results = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(ua.Address))
                    {
                        var str = ua.Address.ToString();
                        if (!str.StartsWith("169.254.", StringComparison.Ordinal) && !results.Contains(str))
                            results.Add(str);
                    }
                }
            }
        }
        catch { }

        return results;
    }

    // Request DTOs
    private sealed record AuthRequest(string? Username, string? Password);
    private sealed record ChangePasswordRequest(string? CurrentPassword, string? NewUsername, string? NewPassword);
    private sealed record UrlsSubmitRequest(string? Urls, int? Limit, bool Unlimited, bool DownloadImmediately = true);
    private sealed record SubredditSubmitRequest(string? Subreddit, string? SearchQuery, RedditSort Sort, RedditTimeframe Timeframe, int? Limit, bool Unlimited, bool DeepSweep, bool DownloadImmediately = true);
    private sealed record UserSubmitRequest(string? Username, RedditSort Sort, RedditTimeframe Timeframe, int? Limit, bool Unlimited, bool DeepSweep, bool DownloadImmediately = true);
    private sealed record SelectToggleRequest(bool Selected);
    private sealed record WatchlistUpsertRequest(SourceMode SourceMode, string? Target, RedditSort Sort, RedditTimeframe Timeframe, int Limit, bool IsUnlimited, bool DeepSweep, bool? Enabled);
    private sealed record SettingsPatchRequest(
        string? OutputDirectory,
        FolderOrganization? FolderOrganization,
        string? CustomPathTemplate,
        bool? PutGalleriesInOwnFolder,
        bool? GroupUserDownloadsInUserFolder,
        bool? PreservePostTimestamps,
        int? MaxConcurrency,
        int? MaxBandwidthKBps,
        bool? SkipExisting,
        bool? UseHistoryTracking,
        bool? EnableContentHashDeduplication,
        bool? EnablePerceptualDeduplication,
        bool? UpgradeLowerResVisualDuplicates,
        WebpConversionMode? WebpConversionMode,
        bool? EmbedMp4Metadata,
        bool? PersistPendingQueue,
        bool? AutoRemoveFailedFromQueue,
        int? AutoSyncWatchlistIntervalHours,
        bool? EnableExternalHostResolvers,
        string? FfmpegPath,
        int? RequestDelayMs,
        bool? IncludeImages,
        bool? IncludeGalleries,
        bool? IncludeVideos,
        NsfwFilter? NsfwFilter,
        string? IncludeKeywords,
        string? ExcludeKeywords,
        string? FlairFilter,
        OrientationFilter? OrientationFilter);
}
