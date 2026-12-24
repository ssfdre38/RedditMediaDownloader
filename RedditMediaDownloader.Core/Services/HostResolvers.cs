using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.Core.Services;

public interface IMediaHostResolver
{
    string Name { get; }
    bool CanHandle(Uri uri);
    Task<IReadOnlyList<MediaItem>> ResolveAsync(
        Uri uri,
        ExtractedPostContext context,
        HttpClient http,
        string userAgent,
        CancellationToken ct);
}

public sealed partial class MediaHostResolverRegistry
{
    private static readonly IMediaHostResolver[] Resolvers =
    [
        new ImgurHostResolver(),
        new RedGifsHostResolver(),
        new StreamableHostResolver(),
        new GiphyHostResolver()
    ];

    public static bool CanResolve(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            return false;

        foreach (var resolver in Resolvers)
        {
            if (resolver.CanHandle(uri))
                return true;
        }
        return false;
    }

    public static async Task<IReadOnlyList<MediaItem>> ResolveAsync(
        string rawUrl,
        ExtractedPostContext context,
        HttpClient http,
        string userAgent,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            return [];

        foreach (var resolver in Resolvers)
        {
            if (!resolver.CanHandle(uri))
                continue;

            try
            {
                var items = await resolver.ResolveAsync(uri, context, http, userAgent, ct);
                if (items.Count > 0)
                {
                    log?.Invoke($"Resolved {items.Count} item(s) via {resolver.Name} for post {context.PostId}");
                    return items;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log?.Invoke($"{resolver.Name} resolver fallback for {rawUrl}: {ex.Message}");
            }
        }

        return [];
    }
}

public sealed partial class ImgurHostResolver : IMediaHostResolver
{
    private const string PublicWebClientId = "546c25a59c58ad7";

    [GeneratedRegex(@"^/(?:a|gallery)/(?:[A-Za-z0-9\-]+-)?(?<id>[A-Za-z0-9]{5,12})/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AlbumPathRegex();

    [GeneratedRegex(@"^/(?<id>[A-Za-z0-9]{5,12})/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SinglePathRegex();

    public string Name => "Imgur";

    public bool CanHandle(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host is not ("imgur.com" or "www.imgur.com" or "m.imgur.com"))
            return false;

        return AlbumPathRegex().IsMatch(uri.AbsolutePath) || SinglePathRegex().IsMatch(uri.AbsolutePath);
    }

    public async Task<IReadOnlyList<MediaItem>> ResolveAsync(
        Uri uri,
        ExtractedPostContext context,
        HttpClient http,
        string userAgent,
        CancellationToken ct)
    {
        var albumMatch = AlbumPathRegex().Match(uri.AbsolutePath);
        if (albumMatch.Success)
        {
            var albumId = albumMatch.Groups["id"].Value;

            // 1. Public Imgur v1 post/album metadata API
            var apiUrl = $"https://api.imgur.com/post/v1/albums/{Uri.EscapeDataString(albumId)}?client_id={PublicWebClientId}&include=media";
            var json = await TryGetStringAsync(http, apiUrl, userAgent, ct);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var parsed = ParseImgurAlbumJson(json, context);
                if (parsed.Count > 0)
                    return parsed;
            }

            // 2. Legacy ajaxalbums fallback
            var ajaxUrl = $"https://imgur.com/ajaxalbums/getimages/{Uri.EscapeDataString(albumId)}/hit.json";
            var ajaxJson = await TryGetStringAsync(http, ajaxUrl, userAgent, ct);
            if (!string.IsNullOrWhiteSpace(ajaxJson))
            {
                var parsed = ParseImgurAjaxAlbumJson(ajaxJson, context);
                if (parsed.Count > 0)
                    return parsed;
            }

            return [];
        }

        var singleMatch = SinglePathRegex().Match(uri.AbsolutePath);
        if (singleMatch.Success)
        {
            var id = singleMatch.Groups["id"].Value;
            var apiUrl = $"https://api.imgur.com/post/v1/media/{Uri.EscapeDataString(id)}?client_id={PublicWebClientId}&include=media";
            var json = await TryGetStringAsync(http, apiUrl, userAgent, ct);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var parsed = ParseImgurAlbumJson(json, context);
                if (parsed.Count > 0)
                    return parsed;
            }

            // Direct image probe fallback
            foreach (var ext in new[] { ".mp4", ".jpg", ".png", ".gif" })
            {
                var candidate = $"https://i.imgur.com/{id}{ext}";
                using var req = new HttpRequestMessage(HttpMethod.Head, candidate);
                req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                var ctType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (resp.IsSuccessStatusCode &&
                    (ctType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                     ctType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)))
                {
                    var kind = ext == ".mp4" ? MediaKind.Video : ext == ".gif" ? MediaKind.Gif : MediaKind.Image;
                    return
                    [
                        new MediaItem
                        {
                            UniqueKey = $"{context.PostId}_imgur_{id}",
                            PostId = context.PostId,
                            Subreddit = context.Subreddit,
                            Author = context.Author,
                            PostTitle = context.Title,
                            PostPermalink = context.Permalink,
                            CreatedUtc = context.CreatedUtc,
                            Score = context.Score,
                            IsNsfw = context.IsNsfw,
                            Kind = kind,
                            MediaUrl = candidate,
                            ThumbnailUrl = context.ThumbnailUrl ?? (kind == MediaKind.Image ? candidate : null),
                            FileExtension = ext,
                            SuggestedFileName = FileNameHelper.BuildSuggestedFileName(context.PostId, context.Title, ext),
                            SourceHost = "i.imgur.com"
                        }
                    ];
                }
            }
        }

        return [];
    }

    public static IReadOnlyList<MediaItem> ParseImgurAlbumJson(string json, ExtractedPostContext context)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("media", out var mediaArr) || mediaArr.ValueKind != JsonValueKind.Array)
            return [];

        var rawEntries = new List<(string Id, string Url, string Ext, MediaKind Kind, int? W, int? H)>();
        foreach (var entry in mediaArr.EnumerateArray())
        {
            var url = entry.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(url))
                continue;

            var cleanUrl = RedditMediaExtractor.NormalizeMediaUrl(url);
            var ext = FileNameHelper.GetExtensionFromUrl(cleanUrl, ".jpg");
            var mime = entry.TryGetProperty("mime_type", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (!string.IsNullOrWhiteSpace(mime))
                ext = FileNameHelper.GetExtensionFromMime(mime, ext);

            var id = entry.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()! : Guid.NewGuid().ToString("N")[..6];
            int? w = entry.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wi) ? wi : null;
            int? h = entry.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hi) ? hi : null;

            var kind = ext switch
            {
                ".mp4" or ".webm" => MediaKind.Video,
                ".gif" => MediaKind.Gif,
                _ => MediaKind.Image
            };

            rawEntries.Add((id, cleanUrl, ext, kind, w, h));
        }

        return BuildAlbumItems(rawEntries, context);
    }

    public static IReadOnlyList<MediaItem> ParseImgurAjaxAlbumJson(string json, ExtractedPostContext context)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("images", out var images) ||
            images.ValueKind != JsonValueKind.Array)
            return [];

        var rawEntries = new List<(string Id, string Url, string Ext, MediaKind Kind, int? W, int? H)>();
        foreach (var entry in images.EnumerateArray())
        {
            var hash = entry.TryGetProperty("hash", out var hEl) && hEl.ValueKind == JsonValueKind.String ? hEl.GetString() : null;
            var rawExt = entry.TryGetProperty("ext", out var eEl) && eEl.ValueKind == JsonValueKind.String ? eEl.GetString() : ".jpg";
            if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(rawExt))
                continue;

            var normalizedExt = FileNameHelper.NormalizeExtension(rawExt);
            var cleanExt = normalizedExt.Equals(".gifv", StringComparison.OrdinalIgnoreCase) ? ".mp4" : normalizedExt;
            var url = $"https://i.imgur.com/{hash}{cleanExt}";
            int? w = entry.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wi) ? wi : null;
            int? h = entry.TryGetProperty("height", out var htEl) && htEl.TryGetInt32(out var hi) ? hi : null;

            var kind = cleanExt switch
            {
                ".mp4" or ".webm" => MediaKind.Video,
                ".gif" => MediaKind.Gif,
                _ => MediaKind.Image
            };

            rawEntries.Add((hash, url, cleanExt, kind, w, h));
        }

        return BuildAlbumItems(rawEntries, context);
    }

    private static List<MediaItem> BuildAlbumItems(
        List<(string Id, string Url, string Ext, MediaKind Kind, int? W, int? H)> entries,
        ExtractedPostContext context)
    {
        var total = entries.Count;
        var results = new List<MediaItem>(total);

        for (var i = 0; i < total; i++)
        {
            var e = entries[i];
            var idx = i + 1;
            var finalKind = total > 1 && e.Kind == MediaKind.Image ? MediaKind.GalleryImage : e.Kind;

            results.Add(new MediaItem
            {
                UniqueKey = $"{context.PostId}_imgur_{idx}_{e.Id}",
                PostId = context.PostId,
                Subreddit = context.Subreddit,
                Author = context.Author,
                PostTitle = context.Title,
                PostPermalink = context.Permalink,
                CreatedUtc = context.CreatedUtc,
                Score = context.Score,
                IsNsfw = context.IsNsfw,
                Kind = finalKind,
                MediaUrl = e.Url,
                ThumbnailUrl = e.Kind == MediaKind.Image ? e.Url : context.ThumbnailUrl,
                Width = e.W,
                Height = e.H,
                GalleryIndex = total > 1 ? idx : 0,
                GalleryTotal = total > 1 ? total : 0,
                FileExtension = e.Ext,
                SuggestedFileName = FileNameHelper.BuildSuggestedFileName(context.PostId, context.Title, e.Ext, total > 1 ? idx : 0, total > 1 ? total : 0),
                SourceHost = "i.imgur.com"
            });
        }

        return results;
    }

    private static async Task<string?> TryGetStringAsync(HttpClient http, string url, string userAgent, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return null;
        return await resp.Content.ReadAsStringAsync(ct);
    }
}

public sealed partial class RedGifsHostResolver : IMediaHostResolver
{
    private static readonly SemaphoreSlim TokenLock = new(1, 1);
    private static string? _cachedGuestToken;
    private static DateTimeOffset _tokenExpiresUtc = DateTimeOffset.MinValue;

    [GeneratedRegex(@"^/(?:watch|ifr)/(?<id>[A-Za-z0-9]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WatchPathRegex();

    public string Name => "RedGifs";

    public bool CanHandle(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host is not ("redgifs.com" or "www.redgifs.com" or "v3.redgifs.com"))
            return false;

        return WatchPathRegex().IsMatch(uri.AbsolutePath);
    }

    public async Task<IReadOnlyList<MediaItem>> ResolveAsync(
        Uri uri,
        ExtractedPostContext context,
        HttpClient http,
        string userAgent,
        CancellationToken ct)
    {
        var match = WatchPathRegex().Match(uri.AbsolutePath);
        if (!match.Success)
            return [];

        var id = match.Groups["id"].Value.ToLowerInvariant();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetGuestTokenAsync(http, userAgent, forceRefresh: attempt > 0, ct);
            if (string.IsNullOrWhiteSpace(token))
                return [];

            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.redgifs.com/v2/gifs/{Uri.EscapeDataString(id)}");
            req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateGuestToken();
                continue;
            }

            if (!resp.IsSuccessStatusCode)
                return [];

            var json = await resp.Content.ReadAsStringAsync(ct);
            var item = ParseRedGifsJson(json, context);
            return item is null ? [] : [item];
        }

        return [];
    }

    public static MediaItem? ParseRedGifsJson(string json, ExtractedPostContext context)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("gif", out var gif) || gif.ValueKind != JsonValueKind.Object)
            return null;

        if (!gif.TryGetProperty("urls", out var urls) || urls.ValueKind != JsonValueKind.Object)
            return null;

        var hdUrl = urls.TryGetProperty("hd", out var hd) && hd.ValueKind == JsonValueKind.String ? hd.GetString() : null;
        var sdUrl = urls.TryGetProperty("sd", out var sd) && sd.ValueKind == JsonValueKind.String ? sd.GetString() : null;
        var mediaUrl = hdUrl ?? sdUrl;
        if (string.IsNullOrWhiteSpace(mediaUrl))
            return null;

        var thumb = urls.TryGetProperty("poster", out var poster) && poster.ValueKind == JsonValueKind.String
            ? poster.GetString()
            : urls.TryGetProperty("thumbnail", out var th) && th.ValueKind == JsonValueKind.String
                ? th.GetString()
                : context.ThumbnailUrl;

        var hasAudio = gif.TryGetProperty("hasAudio", out var ha) && ha.ValueKind == JsonValueKind.True;
        int? width = gif.TryGetProperty("width", out var w) && w.TryGetInt32(out var wi) ? wi : null;
        int? height = gif.TryGetProperty("height", out var h) && h.TryGetInt32(out var hi) ? hi : null;

        return new MediaItem
        {
            UniqueKey = $"{context.PostId}_redgifs",
            PostId = context.PostId,
            Subreddit = context.Subreddit,
            Author = context.Author,
            PostTitle = context.Title,
            PostPermalink = context.Permalink,
            CreatedUtc = context.CreatedUtc,
            Score = context.Score,
            IsNsfw = context.IsNsfw,
            Kind = hasAudio ? MediaKind.Video : MediaKind.Gif,
            MediaUrl = RedditMediaExtractor.NormalizeMediaUrl(mediaUrl),
            HasAudio = hasAudio,
            ThumbnailUrl = thumb,
            Width = width,
            Height = height,
            FileExtension = ".mp4",
            SuggestedFileName = FileNameHelper.BuildSuggestedFileName(context.PostId, context.Title, ".mp4"),
            SourceHost = "redgifs.com"
        };
    }

    private static void InvalidateGuestToken()
    {
        _cachedGuestToken = null;
        _tokenExpiresUtc = DateTimeOffset.MinValue;
    }

    private static async Task<string?> GetGuestTokenAsync(HttpClient http, string userAgent, bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && !string.IsNullOrWhiteSpace(_cachedGuestToken) && DateTimeOffset.UtcNow < _tokenExpiresUtc)
            return _cachedGuestToken;

        await TokenLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && !string.IsNullOrWhiteSpace(_cachedGuestToken) && DateTimeOffset.UtcNow < _tokenExpiresUtc)
                return _cachedGuestToken;

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.redgifs.com/v2/auth/temporary");
            req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("token", out var tok) && tok.ValueKind == JsonValueKind.String)
            {
                _cachedGuestToken = tok.GetString();
                _tokenExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(20);
                return _cachedGuestToken;
            }
            return null;
        }
        finally
        {
            TokenLock.Release();
        }
    }
}

public sealed partial class StreamableHostResolver : IMediaHostResolver
{
    [GeneratedRegex(@"^/(?:e/)?(?<id>[A-Za-z0-9]{4,12})/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ShortcodeRegex();

    public string Name => "Streamable";

    public bool CanHandle(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host is not ("streamable.com" or "www.streamable.com"))
            return false;

        return ShortcodeRegex().IsMatch(uri.AbsolutePath);
    }

    public async Task<IReadOnlyList<MediaItem>> ResolveAsync(
        Uri uri,
        ExtractedPostContext context,
        HttpClient http,
        string userAgent,
        CancellationToken ct)
    {
        var match = ShortcodeRegex().Match(uri.AbsolutePath);
        if (!match.Success)
            return [];

        var code = match.Groups["id"].Value;
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.streamable.com/videos/{Uri.EscapeDataString(code)}");
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return [];

        var json = await resp.Content.ReadAsStringAsync(ct);
        var item = ParseStreamableJson(json, context);
        return item is null ? [] : [item];
    }

    public static MediaItem? ParseStreamableJson(string json, ExtractedPostContext context)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
            return null;

        JsonElement chosen = default;
        if (files.TryGetProperty("mp4", out var mp4) && mp4.ValueKind == JsonValueKind.Object)
            chosen = mp4;
        else if (files.TryGetProperty("mp4-mobile", out var mobile) && mobile.ValueKind == JsonValueKind.Object)
            chosen = mobile;
        else
            return null;

        var rawUrl = chosen.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        var cleanUrl = RedditMediaExtractor.NormalizeMediaUrl(rawUrl);
        int? w = chosen.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wi) ? wi : null;
        int? h = chosen.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hi) ? hi : null;
        var thumb = root.TryGetProperty("thumbnail_url", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? RedditMediaExtractor.NormalizeMediaUrl(tEl.GetString()!)
            : context.ThumbnailUrl;

        return new MediaItem
        {
            UniqueKey = $"{context.PostId}_streamable",
            PostId = context.PostId,
            Subreddit = context.Subreddit,
            Author = context.Author,
            PostTitle = context.Title,
            PostPermalink = context.Permalink,
            CreatedUtc = context.CreatedUtc,
            Score = context.Score,
            IsNsfw = context.IsNsfw,
            Kind = MediaKind.Video,
            MediaUrl = cleanUrl,
            HasAudio = true,
            ThumbnailUrl = thumb,
            Width = w,
            Height = h,
            FileExtension = ".mp4",
            SuggestedFileName = FileNameHelper.BuildSuggestedFileName(context.PostId, context.Title, ".mp4"),
            SourceHost = "streamable.com"
        };
    }
}

public sealed partial class GiphyHostResolver : IMediaHostResolver
{
    [GeneratedRegex(@"^/gifs/(?:[A-Za-z0-9\-]+-)?(?<id>[A-Za-z0-9]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex GiphyPageRegex();

    [GeneratedRegex(@"^/media/(?<id>[A-Za-z0-9]+)(?:/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex GiphyMediaRegex();

    public string Name => "Giphy";

    public bool CanHandle(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host is not ("giphy.com" or "www.giphy.com" or "media.giphy.com" or "i.giphy.com"))
            return false;

        return ExtractGiphyId(uri) is not null;
    }

    public static string? ExtractGiphyId(Uri uri)
    {
        var m1 = GiphyPageRegex().Match(uri.AbsolutePath);
        if (m1.Success) return m1.Groups["id"].Value;

        var m2 = GiphyMediaRegex().Match(uri.AbsolutePath);
        if (m2.Success) return m2.Groups["id"].Value;

        return null;
    }

    public Task<IReadOnlyList<MediaItem>> ResolveAsync(
        Uri uri,
        ExtractedPostContext context,
        HttpClient http,
        string userAgent,
        CancellationToken ct)
    {
        var id = ExtractGiphyId(uri);
        if (string.IsNullOrWhiteSpace(id))
            return Task.FromResult<IReadOnlyList<MediaItem>>([]);

        var mp4Url = $"https://i.giphy.com/media/{id}/giphy.mp4";
        IReadOnlyList<MediaItem> result =
        [
            new MediaItem
            {
                UniqueKey = $"{context.PostId}_giphy_{id}",
                PostId = context.PostId,
                Subreddit = context.Subreddit,
                Author = context.Author,
                PostTitle = context.Title,
                PostPermalink = context.Permalink,
                CreatedUtc = context.CreatedUtc,
                Score = context.Score,
                IsNsfw = context.IsNsfw,
                Kind = MediaKind.Gif,
                MediaUrl = mp4Url,
                HasAudio = false,
                ThumbnailUrl = context.ThumbnailUrl ?? $"https://i.giphy.com/media/{id}/200w.gif",
                FileExtension = ".mp4",
                SuggestedFileName = FileNameHelper.BuildSuggestedFileName(context.PostId, context.Title, ".mp4"),
                SourceHost = "i.giphy.com"
            }
        ];

        return Task.FromResult(result);
    }
}
