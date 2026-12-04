using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.Core.Services;

public sealed record RedditMultiredditInfo(string DisplayName, string Path);

public sealed record OAuthSignInResult(bool Success, string Username, string EncryptedRefreshToken, string Message);

public sealed class RedditClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _noRedirectHttp;
    private readonly SemaphoreSlim _rateGate = new(1, 1);
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private DateTimeOffset _lastRequestUtc = DateTimeOffset.MinValue;
    private string? _cachedToken;
    private DateTimeOffset _tokenExpiresUtc = DateTimeOffset.MinValue;
    private string _cachedTokenKey = string.Empty;

    public RedditClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        var noRedirectHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _noRedirectHttp = new HttpClient(noRedirectHandler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public void InvalidateCachedToken()
    {
        _cachedToken = null;
        _tokenExpiresUtc = DateTimeOffset.MinValue;
        _cachedTokenKey = string.Empty;
    }

    public async Task<IReadOnlyList<MediaItem>> FetchSubredditAsync(
        string subredditInput,
        RedditSort sort,
        RedditTimeframe timeframe,
        int? limit,
        MediaFilterOptions filter,
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        bool deepSweepAllSorts = false,
        Action<IReadOnlyList<MediaItem>>? onBatchFound = null,
        PauseToken pauseToken = default,
        string? searchQuery = null)
    {
        var sub = RedditUrlParser.NormalizeSubreddit(subredditInput);
        if (string.IsNullOrWhiteSpace(sub))
            throw new ArgumentException("Please enter a valid subreddit name or URL.", nameof(subredditInput));

        var isUnlimited = limit is null or <= 0;

        // Subreddit search mode (/r/{sub}/search?restrict_sr=1&q=...)
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var sortSeg = sort == RedditSort.Rising ? "new" : sort.ToString().ToLowerInvariant();
            var searchEndpoint = $"/r/{Uri.EscapeDataString(sub)}/search";
            var searchExtra = $"&restrict_sr=1&q={Uri.EscapeDataString(searchQuery.Trim())}&sort={sortSeg}&t={timeframe.ToString().ToLowerInvariant()}";
            var limitTxt = isUnlimited ? "unlimited" : $"up to {limit} posts";
            log?.Invoke($"Searching r/{sub} for '{searchQuery.Trim()}' ({sortSeg}, {timeframe}, {limitTxt})...");
            return await FetchListingAsync(
                searchEndpoint, searchExtra, isUnlimited ? null : limit, filter, settings, $"r/{sub} search",
                progress, log, onBatchFound, seenPostIds: null, seenKeys: null,
                initialPostsScanned: 0, initialMediaCount: 0, pauseToken, ct,
                originKind: SourceMode.Subreddit, originName: sub);
        }

        if (isUnlimited && deepSweepAllSorts)
        {
            return await FetchSubredditDeepSweepAsync(sub, filter, settings, progress, log, onBatchFound, pauseToken, ct);
        }

        var sortSegment = sort.ToString().ToLowerInvariant();
        var endpoint = $"/r/{Uri.EscapeDataString(sub)}/{sortSegment}";
        var extraQuery = sort == RedditSort.Top ? $"&t={timeframe.ToString().ToLowerInvariant()}" : string.Empty;
        var limitText = isUnlimited ? "unlimited" : $"up to {limit} posts";

        log?.Invoke($"Scanning r/{sub} ({sortSegment}{(sort == RedditSort.Top ? $", {timeframe}" : "")}, {limitText})...");
        return await FetchListingAsync(
            endpoint, extraQuery, isUnlimited ? null : limit, filter, settings, $"r/{sub}",
            progress, log, onBatchFound, seenPostIds: null, seenKeys: null,
            initialPostsScanned: 0, initialMediaCount: 0, pauseToken, ct,
            originKind: SourceMode.Subreddit, originName: sub);
    }

    public async Task<IReadOnlyList<MediaItem>> FetchUserPostsAsync(
        string usernameInput,
        RedditSort sort,
        RedditTimeframe timeframe,
        int? limit,
        MediaFilterOptions filter,
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        bool deepSweepAllSorts = false,
        Action<IReadOnlyList<MediaItem>>? onBatchFound = null,
        PauseToken pauseToken = default)
    {
        var user = RedditUrlParser.NormalizeUsername(usernameInput);
        if (string.IsNullOrWhiteSpace(user))
            throw new ArgumentException("Please enter a valid Reddit username or profile URL.", nameof(usernameInput));

        var isUnlimited = limit is null or <= 0;
        if (isUnlimited && deepSweepAllSorts)
        {
            return await FetchUserDeepSweepAsync(user, filter, settings, progress, log, onBatchFound, pauseToken, ct);
        }

        var sortSegment = sort == RedditSort.Rising ? "new" : sort.ToString().ToLowerInvariant();
        var endpoint = $"/user/{Uri.EscapeDataString(user)}/submitted";
        var extraQuery = $"&sort={sortSegment}" +
                         (sort == RedditSort.Top ? $"&t={timeframe.ToString().ToLowerInvariant()}" : string.Empty);
        var limitText = isUnlimited ? "unlimited" : $"up to {limit} posts";

        log?.Invoke($"Scanning u/{user} posts ({sortSegment}{(sort == RedditSort.Top ? $", {timeframe}" : "")}, {limitText})...");
        return await FetchListingAsync(
            endpoint, extraQuery, isUnlimited ? null : limit, filter, settings, $"u/{user}",
            progress, log, onBatchFound, seenPostIds: null, seenKeys: null,
            initialPostsScanned: 0, initialMediaCount: 0, pauseToken, ct,
            originKind: SourceMode.User, originName: user);
    }

    public async Task<IReadOnlyList<MediaItem>> FetchPersonalFeedAsync(
        PersonalFeedKind feedKind,
        string? targetPathOrSub,
        RedditSort sort,
        RedditTimeframe timeframe,
        int? limit,
        MediaFilterOptions filter,
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        bool deepSweepAllSorts = false,
        Action<IReadOnlyList<MediaItem>>? onBatchFound = null,
        PauseToken pauseToken = default)
    {
        if (!settings.IsSignedInUser)
            throw new InvalidOperationException("Sign in with Reddit OAuth2 in Settings to access your Saved, Upvoted, Subscribed, and Multireddit feeds.");

        var username = settings.OAuthUsername;
        if (string.IsNullOrWhiteSpace(username))
        {
            username = await FetchAuthenticatedUsernameAsync(settings, log, ct);
            settings.OAuthUsername = username;
        }

        var isUnlimited = limit is null or <= 0;

        switch (feedKind)
        {
            case PersonalFeedKind.Saved:
                log?.Invoke($"Scanning u/{username} Saved posts ({(isUnlimited ? "unlimited" : $"up to {limit}")})...");
                return await FetchListingAsync(
                    $"/user/{Uri.EscapeDataString(username)}/saved",
                    "&type=links",
                    isUnlimited ? null : limit,
                    filter, settings, $"u/{username}/saved",
                    progress, log, onBatchFound, null, null, 0, 0, pauseToken, ct,
                    originKind: SourceMode.Personal, originName: "my_saved");

            case PersonalFeedKind.Upvoted:
                log?.Invoke($"Scanning u/{username} Upvoted posts ({(isUnlimited ? "unlimited" : $"up to {limit}")})...");
                return await FetchListingAsync(
                    $"/user/{Uri.EscapeDataString(username)}/upvoted",
                    string.Empty,
                    isUnlimited ? null : limit,
                    filter, settings, $"u/{username}/upvoted",
                    progress, log, onBatchFound, null, null, 0, 0, pauseToken, ct,
                    originKind: SourceMode.Personal, originName: "my_upvoted");

            case PersonalFeedKind.SubscribedSubreddit:
                if (string.IsNullOrWhiteSpace(targetPathOrSub))
                    throw new ArgumentException("Select one of your subscribed subreddits first.");
                return await FetchSubredditAsync(
                    targetPathOrSub, sort, timeframe, limit, filter, settings,
                    progress, log, ct, deepSweepAllSorts, onBatchFound, pauseToken);

            case PersonalFeedKind.Multireddit:
                if (string.IsNullOrWhiteSpace(targetPathOrSub))
                    throw new ArgumentException("Select one of your multireddits first.");
                var cleanMulti = targetPathOrSub.TrimEnd('/');
                var multiName = cleanMulti.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "multireddit";
                var sortSeg = sort.ToString().ToLowerInvariant();
                var extra = sort == RedditSort.Top ? $"&t={timeframe.ToString().ToLowerInvariant()}" : string.Empty;
                log?.Invoke($"Scanning multireddit {cleanMulti} ({sortSeg})...");
                return await FetchListingAsync(
                    $"{cleanMulti}/{sortSeg}",
                    extra,
                    isUnlimited ? null : limit,
                    filter, settings, cleanMulti,
                    progress, log, onBatchFound, null, null, 0, 0, pauseToken, ct,
                    originKind: SourceMode.Personal, originName: $"m_{multiName}");

            default:
                return [];
        }
    }

    public async Task<IReadOnlyList<string>> FetchSubscribedSubredditsAsync(
        AppSettings settings,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (!settings.IsSignedInUser)
            return [];

        var subs = new List<string>();
        string? after = null;

        for (var page = 0; page < 10; page++)
        {
            var query = "limit=100" + (string.IsNullOrEmpty(after) ? string.Empty : $"&after={Uri.EscapeDataString(after)}");
            using var doc = await GetRedditJsonAsync("/subreddits/mine/subscriber", query, settings, log, ct);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("children", out var children) ||
                children.ValueKind != JsonValueKind.Array ||
                children.GetArrayLength() == 0)
            {
                break;
            }

            foreach (var child in children.EnumerateArray())
            {
                if (child.TryGetProperty("data", out var d) &&
                    d.TryGetProperty("display_name", out var name) &&
                    name.ValueKind == JsonValueKind.String)
                {
                    var s = name.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        subs.Add(s);
                }
            }

            after = data.TryGetProperty("after", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            if (string.IsNullOrWhiteSpace(after))
                break;
        }

        subs.Sort(StringComparer.OrdinalIgnoreCase);
        return subs;
    }

    public async Task<IReadOnlyList<RedditMultiredditInfo>> FetchMultiredditsAsync(
        AppSettings settings,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (!settings.IsSignedInUser)
            return [];

        var multis = new List<RedditMultiredditInfo>();
        using var doc = await GetRedditJsonAsync("/api/multi/mine", string.Empty, settings, log, ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return multis;

        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.TryGetProperty("data", out var d))
            {
                var name = d.TryGetProperty("display_name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var path = d.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
                    multis.Add(new RedditMultiredditInfo(name, path));
            }
        }

        return multis.OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<MediaItem>> FetchFromUrlsAsync(
        IReadOnlyList<string> inputs,
        int? listingLimitPerTarget,
        MediaFilterOptions filter,
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        bool deepSweepAllSorts = false,
        Action<IReadOnlyList<MediaItem>>? onBatchFound = null,
        PauseToken pauseToken = default)
    {
        var allMedia = new List<MediaItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var postsScanned = 0;

        for (var i = 0; i < inputs.Count; i++)
        {
            await pauseToken.WaitWhilePausedAsync(ct);
            ct.ThrowIfCancellationRequested();

            var raw = inputs[i];
            var target = RedditUrlParser.Parse(raw);

            progress?.Report(new ScanProgress(
                $"Resolving ({i + 1}/{inputs.Count}): {raw}",
                postsScanned,
                allMedia.Count,
                i + 1,
                inputs.Count));

            try
            {
                if (target.Kind is ParsedTargetKind.ShareLink or ParsedTargetKind.VRedditLink &&
                    !string.IsNullOrWhiteSpace(target.Url))
                {
                    log?.Invoke($"Resolving redirect for {target.Url}...");
                    var resolvedUrl = await ResolveRedirectUrlAsync(target.Url, settings.UserAgent, ct);
                    if (!string.IsNullOrWhiteSpace(resolvedUrl))
                    {
                        log?.Invoke($"Resolved to {resolvedUrl}");
                        target = RedditUrlParser.Parse(resolvedUrl);
                    }
                    else
                    {
                        log?.Invoke($"Could not resolve redirect for {raw}.");
                        continue;
                    }
                }

                switch (target.Kind)
                {
                    case ParsedTargetKind.Post when !string.IsNullOrWhiteSpace(target.PostId):
                    {
                        var extracted = await FetchPostByIdAsync(target.PostId, filter, settings, log, ct);
                        postsScanned++;
                        var newlyAdded = AddUnique(allMedia, seenKeys, extracted);
                        if (newlyAdded.Count > 0)
                            onBatchFound?.Invoke(newlyAdded);
                        else if (extracted.Count == 0)
                            log?.Invoke($"Post {target.PostId}: no downloadable media matched current filters.");
                        break;
                    }

                    case ParsedTargetKind.DirectMedia when !string.IsNullOrWhiteSpace(target.Url):
                    {
                        var direct = RedditMediaExtractor.CreateFromDirectUrl(target.Url);
                        postsScanned++;
                        if (filter.MatchesKind(direct.Kind))
                        {
                            var newlyAdded = AddUnique(allMedia, seenKeys, [direct]);
                            if (newlyAdded.Count > 0)
                                onBatchFound?.Invoke(newlyAdded);
                            log?.Invoke($"Queued direct media: {direct.SuggestedFileName}");
                        }
                        break;
                    }

                    case ParsedTargetKind.ExternalHost when !string.IsNullOrWhiteSpace(target.Url):
                    {
                        postsScanned++;
                        var shortId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.Url)))[..8].ToLowerInvariant();
                        var ctx = new ExtractedPostContext(
                            shortId, "external", "direct", Path.GetFileName(new Uri(target.Url).AbsolutePath.Trim('/')) is { Length: > 0 } slug ? slug : "media",
                            target.Url, DateTimeOffset.UtcNow, 0, false, null, target.Url);

                        var resolved = await MediaHostResolverRegistry.ResolveAsync(target.Url, ctx, _http, settings.UserAgent, log, ct);
                        var filtered = RedditMediaExtractor.ApplyItemFilters(resolved, filter);
                        var newlyAdded = AddUnique(allMedia, seenKeys, filtered);
                        if (newlyAdded.Count > 0)
                            onBatchFound?.Invoke(newlyAdded);
                        break;
                    }

                    case ParsedTargetKind.Subreddit when !string.IsNullOrWhiteSpace(target.Subreddit):
                    {
                        var subItems = await FetchSubredditAsync(
                            target.Subreddit,
                            target.Sort ?? RedditSort.Hot,
                            target.Timeframe ?? RedditTimeframe.All,
                            listingLimitPerTarget,
                            filter,
                            settings,
                            progress,
                            log,
                            ct,
                            deepSweepAllSorts,
                            batch =>
                            {
                                var uniqueBatch = AddUnique(allMedia, seenKeys, batch);
                                if (uniqueBatch.Count > 0)
                                    onBatchFound?.Invoke(uniqueBatch);
                            },
                            pauseToken);
                        AddUnique(allMedia, seenKeys, subItems);
                        break;
                    }

                    case ParsedTargetKind.User when !string.IsNullOrWhiteSpace(target.Username):
                    {
                        var userItems = await FetchUserPostsAsync(
                            target.Username,
                            target.Sort ?? RedditSort.New,
                            target.Timeframe ?? RedditTimeframe.All,
                            listingLimitPerTarget,
                            filter,
                            settings,
                            progress,
                            log,
                            ct,
                            deepSweepAllSorts,
                            batch =>
                            {
                                var uniqueBatch = AddUnique(allMedia, seenKeys, batch);
                                if (uniqueBatch.Count > 0)
                                    onBatchFound?.Invoke(uniqueBatch);
                            },
                            pauseToken);
                        AddUnique(allMedia, seenKeys, userItems);
                        break;
                    }

                    default:
                        log?.Invoke($"Unrecognized URL/input skipped: {raw}");
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log?.Invoke($"Failed to process '{raw}': {ex.Message}");
            }

            progress?.Report(new ScanProgress(
                $"Processed {i + 1}/{inputs.Count} inputs ({allMedia.Count:N0} media found)",
                postsScanned,
                allMedia.Count,
                i + 1,
                inputs.Count));
        }

        return allMedia;
    }

    public async Task<IReadOnlyList<MediaItem>> FetchPostByIdAsync(
        string postId,
        MediaFilterOptions filter,
        AppSettings settings,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var endpoint = $"/comments/{Uri.EscapeDataString(postId)}";
        using var doc = await GetRedditJsonAsync(endpoint, "limit=1&depth=1", settings, log, ct);

        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return [];

        var listing = doc.RootElement[0];
        if (!listing.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("children", out var children) ||
            children.ValueKind != JsonValueKind.Array ||
            children.GetArrayLength() == 0)
        {
            return [];
        }

        var postWrapper = children[0];
        if (!postWrapper.TryGetProperty("data", out var postData))
            return [];

        return await ExtractPostWithExternalResolversAsync(postData, filter, settings, log, ct);
    }

    public async Task<(bool Success, string Message)> TestOAuthAsync(
        string clientId,
        string clientSecret,
        string deviceId,
        string userAgent,
        CancellationToken ct = default)
    {
        try
        {
            var token = await RequestAppOnlyTokenAsync(clientId.Trim(), clientSecret.Trim(), deviceId, userAgent, ct);
            var mode = string.IsNullOrWhiteSpace(clientSecret) ? "Installed App" : "Script/Confidential App";
            return string.IsNullOrWhiteSpace(token.AccessToken)
                ? (false, "Reddit returned an empty access token.")
                : (true, $"OAuth2 ({mode}) authenticated! Token valid for ~{Math.Max(1, (int)(token.ExpiresUtc - DateTimeOffset.UtcNow).TotalMinutes)} min.");
        }
        catch (Exception ex)
        {
            return (false, $"OAuth2 failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 1-click browser OAuth2 authorization code sign-in over a temporary localhost loopback callback.
    /// Redirect URI in Reddit app settings must be http://localhost:{redirectPort}/callback
    /// </summary>
    public async Task<OAuthSignInResult> SignInInteractiveAsync(
        string clientId,
        string clientSecret,
        int redirectPort,
        string userAgent,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            return new OAuthSignInResult(false, string.Empty, string.Empty, "Enter your Reddit Client ID first.");

        var port = redirectPort is >= 1024 and <= 65535 ? redirectPort : 65010;
        var redirectUri = $"http://localhost:{port}/callback";
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/callback/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            return new OAuthSignInResult(false, string.Empty, string.Empty,
                $"Could not open local callback listener on port {port}: {ex.Message}");
        }

        var authUrl = "https://www.reddit.com/api/v1/authorize" +
                      $"?client_id={Uri.EscapeDataString(clientId.Trim())}" +
                      "&response_type=code" +
                      $"&state={Uri.EscapeDataString(state)}" +
                      $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                      "&duration=permanent" +
                      "&scope=read%20history%20identity%20mysubreddits";

        try
        {
            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            return new OAuthSignInResult(false, string.Empty, string.Empty, $"Failed to open browser: {ex.Message}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

        HttpListenerContext ctx;
        try
        {
            ctx = await listener.GetContextAsync().WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            return new OAuthSignInResult(false, string.Empty, string.Empty, "Browser sign-in timed out or was cancelled.");
        }

        var query = ctx.Request.QueryString;
        var returnedState = query["state"];
        var error = query["error"];
        var code = query["code"];

        if (!string.IsNullOrWhiteSpace(error))
        {
            await WriteCallbackHtmlAsync(ctx.Response, "Reddit Sign-In Cancelled", $"Reddit returned: {WebUtility.HtmlEncode(error)}. You may close this tab.");
            return new OAuthSignInResult(false, string.Empty, string.Empty, $"Reddit sign-in denied: {error}");
        }

        if (!string.Equals(state, returnedState, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(code))
        {
            await WriteCallbackHtmlAsync(ctx.Response, "Sign-In Verification Failed", "Invalid OAuth state or missing authorization code. Please retry from the app.");
            return new OAuthSignInResult(false, string.Empty, string.Empty, "OAuth state mismatch or missing authorization code.");
        }

        try
        {
            var (accessToken, refreshToken, expiresUtc) = await ExchangeAuthorizationCodeAsync(
                clientId.Trim(), clientSecret.Trim(), code, redirectUri, userAgent, ct);

            var username = await FetchUsernameWithBearerAsync(accessToken, userAgent, ct);
            var encryptedRefresh = SecretProtector.Protect(refreshToken);

            _cachedToken = accessToken;
            _tokenExpiresUtc = expiresUtc;
            _cachedTokenKey = $"{clientId.Trim()}:user:{encryptedRefresh}";

            await WriteCallbackHtmlAsync(ctx.Response, "Signed In to Reddit!",
                $"Authenticated as <strong>u/{WebUtility.HtmlEncode(username)}</strong>. You can close this browser tab and return to Reddit Media Downloader.");

            return new OAuthSignInResult(true, username, encryptedRefresh, $"Signed in as u/{username}!");
        }
        catch (Exception ex)
        {
            await WriteCallbackHtmlAsync(ctx.Response, "Token Exchange Failed", WebUtility.HtmlEncode(ex.Message));
            return new OAuthSignInResult(false, string.Empty, string.Empty, $"Token exchange failed: {ex.Message}");
        }
    }

    private async Task<IReadOnlyList<MediaItem>> ExtractPostWithExternalResolversAsync(
        JsonElement postData,
        MediaFilterOptions filter,
        AppSettings settings,
        Action<string>? log,
        CancellationToken ct)
    {
        var nativeItems = RedditMediaExtractor.ExtractFromPost(postData, filter, out var extCtx);

        if (settings.EnableExternalHostResolvers &&
            extCtx is not null &&
            !string.IsNullOrWhiteSpace(extCtx.ExternalUrl))
        {
            var resolved = await MediaHostResolverRegistry.ResolveAsync(
                extCtx.ExternalUrl, extCtx, _http, settings.UserAgent, log, ct);
            var filteredResolved = RedditMediaExtractor.ApplyItemFilters(resolved, filter);
            if (filteredResolved.Count > 0)
                return filteredResolved;
        }

        return nativeItems;
    }

    private async Task<IReadOnlyList<MediaItem>> FetchSubredditDeepSweepAsync(
        string sub,
        MediaFilterOptions filter,
        AppSettings settings,
        IProgress<ScanProgress>? progress,
        Action<string>? log,
        Action<IReadOnlyList<MediaItem>>? onBatchFound,
        PauseToken pauseToken,
        CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(sub);
        (string Label, string Endpoint, string ExtraQuery)[] passes =
        [
            ("new", $"/r/{encoded}/new", string.Empty),
            ("hot", $"/r/{encoded}/hot", string.Empty),
            ("top/all", $"/r/{encoded}/top", "&t=all"),
            ("top/year", $"/r/{encoded}/top", "&t=year"),
            ("top/month", $"/r/{encoded}/top", "&t=month"),
            ("top/week", $"/r/{encoded}/top", "&t=week"),
            ("top/day", $"/r/{encoded}/top", "&t=day"),
            ("rising", $"/r/{encoded}/rising", string.Empty)
        ];

        return await RunDeepSweepPassesAsync($"r/{sub}", passes, filter, settings, progress, log, onBatchFound, pauseToken, ct, SourceMode.Subreddit, sub);
    }

    private async Task<IReadOnlyList<MediaItem>> FetchUserDeepSweepAsync(
        string user,
        MediaFilterOptions filter,
        AppSettings settings,
        IProgress<ScanProgress>? progress,
        Action<string>? log,
        Action<IReadOnlyList<MediaItem>>? onBatchFound,
        PauseToken pauseToken,
        CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(user);
        (string Label, string Endpoint, string ExtraQuery)[] passes =
        [
            ("new", $"/user/{encoded}/submitted", "&sort=new"),
            ("top/all", $"/user/{encoded}/submitted", "&sort=top&t=all"),
            ("top/year", $"/user/{encoded}/submitted", "&sort=top&t=year"),
            ("top/month", $"/user/{encoded}/submitted", "&sort=top&t=month"),
            ("hot", $"/user/{encoded}/submitted", "&sort=hot")
        ];

        return await RunDeepSweepPassesAsync($"u/{user}", passes, filter, settings, progress, log, onBatchFound, pauseToken, ct, SourceMode.User, user);
    }

    private async Task<IReadOnlyList<MediaItem>> RunDeepSweepPassesAsync(
        string targetLabel,
        (string Label, string Endpoint, string ExtraQuery)[] passes,
        MediaFilterOptions filter,
        AppSettings settings,
        IProgress<ScanProgress>? progress,
        Action<string>? log,
        Action<IReadOnlyList<MediaItem>>? onBatchFound,
        PauseToken pauseToken,
        CancellationToken ct,
        SourceMode originKind,
        string originName)
    {
        var allItems = new List<MediaItem>();
        var seenPostIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        log?.Invoke($"Starting unlimited deep sweep of {targetLabel} across {passes.Length} sort views...");

        for (var i = 0; i < passes.Length; i++)
        {
            await pauseToken.WaitWhilePausedAsync(ct);
            ct.ThrowIfCancellationRequested();

            var pass = passes[i];
            var passLabel = $"{targetLabel} [{pass.Label}]";
            var beforePosts = seenPostIds.Count;

            var passItems = await FetchListingAsync(
                pass.Endpoint,
                pass.ExtraQuery,
                limit: null,
                filter,
                settings,
                passLabel,
                progress,
                log,
                onBatchFound,
                seenPostIds,
                seenKeys,
                initialPostsScanned: seenPostIds.Count,
                initialMediaCount: allItems.Count,
                pauseToken,
                ct,
                originKind: originKind,
                originName: originName);

            allItems.AddRange(passItems);
            var newUniquePosts = seenPostIds.Count - beforePosts;

            if (i == 0 && newUniquePosts < 800)
            {
                log?.Invoke($"Completed {targetLabel} in first pass ({seenPostIds.Count:N0} unique posts, {allItems.Count:N0} media items) — entire listing covered.");
                break;
            }
        }

        log?.Invoke($"Unlimited deep sweep of {targetLabel} complete: {seenPostIds.Count:N0} unique posts scanned, {allItems.Count:N0} media items found.");
        return allItems;
    }

    private async Task<IReadOnlyList<MediaItem>> FetchListingAsync(
        string endpoint,
        string extraQuery,
        int? limit,
        MediaFilterOptions filter,
        AppSettings settings,
        string displayLabel,
        IProgress<ScanProgress>? progress,
        Action<string>? log,
        Action<IReadOnlyList<MediaItem>>? onBatchFound,
        HashSet<string>? seenPostIds,
        HashSet<string>? seenKeys,
        int initialPostsScanned,
        int initialMediaCount,
        PauseToken pauseToken,
        CancellationToken ct,
        SourceMode? originKind = null,
        string? originName = null)
    {
        var isUnlimited = limit is null or <= 0;
        var maxPosts = isUnlimited ? int.MaxValue : limit!.Value;

        var items = new List<MediaItem>();
        seenKeys ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        seenPostIds ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAfterCursors = new HashSet<string>(StringComparer.Ordinal);

        var passPostsScanned = 0;
        string? after = null;
        var page = 0;

        while (passPostsScanned < maxPosts)
        {
            await pauseToken.WaitWhilePausedAsync(ct);
            ct.ThrowIfCancellationRequested();

            page++;
            var batchSize = isUnlimited ? 100 : Math.Min(100, maxPosts - passPostsScanned);
            var query = $"limit={batchSize}{extraQuery}" +
                        (string.IsNullOrEmpty(after) ? string.Empty : $"&after={Uri.EscapeDataString(after)}");

            var progressLabel = isUnlimited
                ? $"Fetching {displayLabel} page {page} ({initialPostsScanned + passPostsScanned:N0} posts, {initialMediaCount + items.Count:N0} media)..."
                : $"Fetching {displayLabel} page {page} ({passPostsScanned}/{maxPosts} posts)...";

            progress?.Report(new ScanProgress(
                progressLabel,
                initialPostsScanned + passPostsScanned,
                initialMediaCount + items.Count));

            using var doc = await GetRedditJsonAsync(endpoint, query, settings, log, ct);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("children", out var children) ||
                children.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            var pageCount = children.GetArrayLength();
            if (pageCount == 0)
                break;

            var pageMedia = new List<MediaItem>();
            foreach (var child in children.EnumerateArray())
            {
                if (passPostsScanned >= maxPosts)
                    break;

                // Skip non-post items (e.g. saved comments t1)
                if (child.TryGetProperty("kind", out var kindEl) &&
                    kindEl.ValueKind == JsonValueKind.String &&
                    !string.Equals(kindEl.GetString(), "t3", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!child.TryGetProperty("data", out var postData))
                    continue;

                passPostsScanned++;

                var postId = postData.TryGetProperty("id", out var idElem) && idElem.ValueKind == JsonValueKind.String
                    ? idElem.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(postId) && !seenPostIds.Add(postId))
                    continue;

                var extracted = await ExtractPostWithExternalResolversAsync(postData, filter, settings, log, ct);
                if (originKind is not null)
                {
                    foreach (var media in extracted)
                    {
                        media.SourceOriginKind = originKind;
                        media.SourceOriginName = originName;
                    }
                }
                var newlyAdded = AddUnique(items, seenKeys, extracted);
                if (newlyAdded.Count > 0)
                    pageMedia.AddRange(newlyAdded);
            }

            if (pageMedia.Count > 0)
                onBatchFound?.Invoke(pageMedia);

            after = data.TryGetProperty("after", out var afterElem) && afterElem.ValueKind == JsonValueKind.String
                ? afterElem.GetString()
                : null;

            progress?.Report(new ScanProgress(
                $"Scanned {initialPostsScanned + passPostsScanned:N0} posts from {displayLabel} ({initialMediaCount + items.Count:N0} media found)",
                initialPostsScanned + passPostsScanned,
                initialMediaCount + items.Count));

            if (string.IsNullOrWhiteSpace(after) || !seenAfterCursors.Add(after))
                break;
        }

        log?.Invoke($"Finished {displayLabel}: {passPostsScanned:N0} posts checked, {items.Count:N0} new media items found.");
        return items;
    }

    private async Task<JsonDocument> GetRedditJsonAsync(
        string endpointPath,
        string queryString,
        AppSettings settings,
        Action<string>? log,
        CancellationToken ct)
    {
        var useOAuth = settings.HasOAuthCredentials;
        string? bearerToken = null;
        if (useOAuth)
        {
            bearerToken = await GetOrRefreshTokenAsync(settings, log, ct);
        }

        var normalizedPath = endpointPath.StartsWith('/') ? endpointPath : "/" + endpointPath;
        string url;
        if (useOAuth && !string.IsNullOrEmpty(bearerToken))
        {
            url = $"https://oauth.reddit.com{normalizedPath}?raw_json=1" +
                  (string.IsNullOrEmpty(queryString) ? string.Empty : "&" + queryString);
        }
        else
        {
            var jsonPath = normalizedPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? normalizedPath
                : normalizedPath.TrimEnd('/') + ".json";
            url = $"https://www.reddit.com{jsonPath}?raw_json=1" +
                  (string.IsNullOrEmpty(queryString) ? string.Empty : "&" + queryString);
        }

        const int maxAttempts = 4;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            await WaitForRateGateAsync(settings, useOAuth, ct);

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var ua = string.IsNullOrWhiteSpace(settings.UserAgent)
                ? "windows:RedditMediaDownloader:v2.0.0 (by /u/dotnet_desktop_app)"
                : settings.UserAgent.Trim();
            req.Headers.TryAddWithoutValidation("User-Agent", ua);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (!string.IsNullOrEmpty(bearerToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempt < maxAttempts)
            {
                var delay = attempt * 2.0;
                log?.Invoke($"Reddit request timed out; retrying in {delay:0.0}s (attempt {attempt}/{maxAttempts})...");
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                continue;
            }

            using (resp)
            {
                if (TryGetHeaderDouble(resp.Headers, "X-Ratelimit-Remaining", out var remaining) &&
                    remaining <= 1 &&
                    TryGetHeaderDouble(resp.Headers, "X-Ratelimit-Reset", out var resetSeconds) &&
                    resetSeconds > 0 && resetSeconds <= 60)
                {
                    log?.Invoke($"Approaching Reddit rate limit; pausing {resetSeconds:0}s...");
                    await Task.Delay(TimeSpan.FromSeconds(resetSeconds + 0.5), ct);
                }

                if (resp.StatusCode == HttpStatusCode.TooManyRequests ||
                    (int)resp.StatusCode is 500 or 502 or 503 or 504)
                {
                    if (attempt == maxAttempts)
                    {
                        throw new HttpRequestException(
                            $"Reddit returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}) after {maxAttempts} attempts. " +
                            "Consider waiting a moment or signing in with Reddit OAuth2 in Settings.");
                    }

                    var delaySeconds = ComputeRetryDelaySeconds(resp, attempt);
                    log?.Invoke($"HTTP {(int)resp.StatusCode} from Reddit; retrying in {delaySeconds:0.0}s (attempt {attempt}/{maxAttempts})...");
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.Unauthorized && useOAuth && attempt == 1)
                {
                    _cachedToken = null;
                    bearerToken = await GetOrRefreshTokenAsync(settings, log, ct);
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.NotFound)
                    throw new HttpRequestException("Target not found on Reddit (404). Check the subreddit, username, or post URL.");

                if (resp.StatusCode == HttpStatusCode.Forbidden)
                {
                    var msg = useOAuth
                        ? "Access denied by Reddit (403). The subreddit/user may be private, quarantined, or restricted."
                        : "Reddit blocked unauthenticated JSON access (403). Open Settings and configure a free Reddit OAuth2 Client ID (or 1-click Sign In) to use oauth.reddit.com.";
                    throw new HttpRequestException(msg);
                }

                resp.EnsureSuccessStatusCode();

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            }
        }

        throw new InvalidOperationException("Unexpected retry loop exit.");
    }

    private async Task<string?> ResolveRedirectUrlAsync(string url, string userAgent, CancellationToken ct)
    {
        var current = url;
        var ua = string.IsNullOrWhiteSpace(userAgent)
            ? "windows:RedditMediaDownloader:v2.0.0 (by /u/dotnet_desktop_app)"
            : userAgent.Trim();

        for (var hop = 0; hop < 6; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("User-Agent", ua);

            using var resp = await _noRedirectHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is not null)
            {
                var nextUri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(new Uri(current), resp.Headers.Location);

                current = nextUri.ToString();

                var parsed = RedditUrlParser.Parse(current);
                if (parsed.Kind is ParsedTargetKind.Post or ParsedTargetKind.Subreddit or ParsedTargetKind.User or ParsedTargetKind.DirectMedia)
                    return current;

                continue;
            }

            return current;
        }

        return current;
    }

    private async Task<string?> GetOrRefreshTokenAsync(AppSettings settings, Action<string>? log, CancellationToken ct)
    {
        var key = settings.IsSignedInUser
            ? $"{settings.OAuthClientId.Trim()}:user:{settings.EncryptedOAuthRefreshToken}"
            : $"{settings.OAuthClientId.Trim()}:{settings.OAuthClientSecret.Trim()}";

        if (_cachedToken is not null &&
            _cachedTokenKey == key &&
            DateTimeOffset.UtcNow < _tokenExpiresUtc - TimeSpan.FromMinutes(2))
        {
            return _cachedToken;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_cachedToken is not null &&
                _cachedTokenKey == key &&
                DateTimeOffset.UtcNow < _tokenExpiresUtc - TimeSpan.FromMinutes(2))
            {
                return _cachedToken;
            }

            (string AccessToken, DateTimeOffset ExpiresUtc) result;
            if (settings.IsSignedInUser)
            {
                var refreshToken = SecretProtector.Unprotect(settings.EncryptedOAuthRefreshToken);
                if (!string.IsNullOrWhiteSpace(refreshToken))
                {
                    log?.Invoke($"Refreshing Reddit OAuth2 session for u/{settings.OAuthUsername}...");
                    result = await RefreshUserTokenAsync(
                        settings.OAuthClientId.Trim(),
                        settings.OAuthClientSecret.Trim(),
                        refreshToken,
                        settings.UserAgent,
                        ct);
                }
                else
                {
                    log?.Invoke("Authenticating with Reddit OAuth2 (app-only)...");
                    result = await RequestAppOnlyTokenAsync(
                        settings.OAuthClientId.Trim(),
                        settings.OAuthClientSecret.Trim(),
                        settings.OAuthDeviceId,
                        settings.UserAgent,
                        ct);
                }
            }
            else
            {
                log?.Invoke("Authenticating with Reddit OAuth2...");
                result = await RequestAppOnlyTokenAsync(
                    settings.OAuthClientId.Trim(),
                    settings.OAuthClientSecret.Trim(),
                    settings.OAuthDeviceId,
                    settings.UserAgent,
                    ct);
            }

            _cachedToken = result.AccessToken;
            _tokenExpiresUtc = result.ExpiresUtc;
            _cachedTokenKey = key;
            return _cachedToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<(string AccessToken, DateTimeOffset ExpiresUtc)> RequestAppOnlyTokenAsync(
        string clientId,
        string clientSecret,
        string deviceId,
        string userAgent,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.reddit.com/api/v1/access_token");
        var ua = string.IsNullOrWhiteSpace(userAgent)
            ? "windows:RedditMediaDownloader:v2.0.0 (by /u/dotnet_desktop_app)"
            : userAgent.Trim();
        req.Headers.TryAddWithoutValidation("User-Agent", ua);

        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);

        if (string.IsNullOrWhiteSpace(clientSecret))
        {
            var safeDeviceId = string.IsNullOrWhiteSpace(deviceId) || deviceId.Length < 20
                ? Guid.NewGuid().ToString()
                : deviceId;
            req.Content = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("grant_type", "https://oauth.reddit.com/grants/installed_client"),
                new KeyValuePair<string, string>("device_id", safeDeviceId)
            ]);
        }
        else
        {
            req.Content = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            ]);
        }

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}: {body}");

        using var doc = JsonDocument.Parse(body);
        var token = doc.RootElement.TryGetProperty("access_token", out var tok) ? tok.GetString() : null;
        var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var s) ? s : 3600;

        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("No access_token in Reddit OAuth response.");

        return (token, DateTimeOffset.UtcNow.AddSeconds(expiresIn));
    }

    private async Task<(string AccessToken, string RefreshToken, DateTimeOffset ExpiresUtc)> ExchangeAuthorizationCodeAsync(
        string clientId,
        string clientSecret,
        string code,
        string redirectUri,
        string userAgent,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.reddit.com/api/v1/access_token");
        req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(userAgent) ? "windows:RedditMediaDownloader:v2.0.0" : userAgent.Trim());
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        req.Content = new FormUrlEncodedContent([
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("code", code),
            new KeyValuePair<string, string>("redirect_uri", redirectUri)
        ]);

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}: {body}");

        using var doc = JsonDocument.Parse(body);
        var access = doc.RootElement.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        var refresh = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var s) ? s : 3600;

        if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(refresh))
            throw new InvalidOperationException("Reddit did not return both access_token and refresh_token.");

        return (access, refresh, DateTimeOffset.UtcNow.AddSeconds(expiresIn));
    }

    private async Task<(string AccessToken, DateTimeOffset ExpiresUtc)> RefreshUserTokenAsync(
        string clientId,
        string clientSecret,
        string refreshToken,
        string userAgent,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.reddit.com/api/v1/access_token");
        req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(userAgent) ? "windows:RedditMediaDownloader:v2.0.0" : userAgent.Trim());
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        req.Content = new FormUrlEncodedContent([
            new KeyValuePair<string, string>("grant_type", "refresh_token"),
            new KeyValuePair<string, string>("refresh_token", refreshToken)
        ]);

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Refresh token failed (HTTP {(int)resp.StatusCode}). Please sign in again in Settings.");

        using var doc = JsonDocument.Parse(body);
        var access = doc.RootElement.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var s) ? s : 3600;

        if (string.IsNullOrWhiteSpace(access))
            throw new InvalidOperationException("No access_token in refresh response.");

        return (access, DateTimeOffset.UtcNow.AddSeconds(expiresIn));
    }

    private async Task<string> FetchAuthenticatedUsernameAsync(AppSettings settings, Action<string>? log, CancellationToken ct)
    {
        using var doc = await GetRedditJsonAsync("/api/v1/me", string.Empty, settings, log, ct);
        return doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString() ?? "me"
            : "me";
    }

    private async Task<string> FetchUsernameWithBearerAsync(string bearerToken, string userAgent, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://oauth.reddit.com/api/v1/me");
        req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(userAgent) ? "windows:RedditMediaDownloader:v2.0.0" : userAgent.Trim());
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString() ?? "user"
            : "user";
    }

    private static async Task WriteCallbackHtmlAsync(HttpListenerResponse response, string heading, string message)
    {
        var html = $$"""
        <!doctype html>
        <html>
        <head><meta charset="utf-8"><title>{{heading}}</title>
        <style>body{background:#0D1017;color:#F1F5F9;font-family:Segoe UI,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0}
        .card{background:#151A24;border:1px solid #273145;border-radius:12px;padding:32px;max-width:440px;text-align:center}
        h2{color:#FF6E40;margin-top:0}</style></head>
        <body><div class="card"><h2>{{heading}}</h2><p>{{message}}</p></div></body></html>
        """;
        var bytes = Encoding.UTF8.GetBytes(html);
        response.StatusCode = 200;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private async Task WaitForRateGateAsync(AppSettings settings, bool useOAuth, CancellationToken ct)
    {
        var delayMs = useOAuth
            ? Math.Min(settings.RequestDelayMs, 350)
            : Math.Max(settings.RequestDelayMs, 300);

        await _rateGate.WaitAsync(ct);
        try
        {
            var elapsed = DateTimeOffset.UtcNow - _lastRequestUtc;
            var remaining = TimeSpan.FromMilliseconds(delayMs) - elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, ct);

            _lastRequestUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            _rateGate.Release();
        }
    }

    private static double ComputeRetryDelaySeconds(HttpResponseMessage resp, int attempt)
    {
        if (resp.Headers.RetryAfter?.Delta is { TotalSeconds: > 0 } delta)
            return Math.Clamp(delta.TotalSeconds, 1, 60);

        if (TryGetHeaderDouble(resp.Headers, "X-Ratelimit-Reset", out var reset) && reset > 0)
            return Math.Clamp(reset + 0.5, 1, 60);

        return Math.Min(30, Math.Pow(2, attempt) * 1.5);
    }

    private static bool TryGetHeaderDouble(HttpResponseHeaders headers, string name, out double value)
    {
        value = 0;
        if (headers.TryGetValues(name, out var values))
        {
            var first = values.FirstOrDefault();
            return double.TryParse(first, System.Globalization.CultureInfo.InvariantCulture, out value);
        }
        return false;
    }

    private static List<MediaItem> AddUnique(List<MediaItem> target, HashSet<string> seenKeys, IReadOnlyList<MediaItem> items)
    {
        var added = new List<MediaItem>();
        foreach (var item in items)
        {
            if (seenKeys.Add(item.UniqueKey))
            {
                target.Add(item);
                added.Add(item);
            }
        }
        return added;
    }

    public void Dispose()
    {
        _http.Dispose();
        _noRedirectHttp.Dispose();
        _rateGate.Dispose();
        _tokenLock.Dispose();
    }
}
