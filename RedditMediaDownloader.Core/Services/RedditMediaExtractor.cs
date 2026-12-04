using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.Core.Services;

public sealed record ExtractedPostContext(
    string PostId,
    string Subreddit,
    string Author,
    string Title,
    string Permalink,
    DateTimeOffset CreatedUtc,
    int Score,
    bool IsNsfw,
    string? ThumbnailUrl,
    string? ExternalUrl,
    string? Flair = null);

public static class RedditMediaExtractor
{
    private static readonly HashSet<string> DirectMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".gifv", ".webp", ".mp4", ".webm", ".mov", ".avif"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mov"
    };

    private static readonly HashSet<string> DirectImageHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "i.redd.it", "preview.redd.it", "i.imgur.com", "files.catbox.moe", "litter.catbox.moe"
    };

    public static IReadOnlyList<MediaItem> ExtractFromPost(JsonElement postData, MediaFilterOptions filter) =>
        ExtractFromPost(postData, filter, out _);

    public static IReadOnlyList<MediaItem> ExtractFromPost(
        JsonElement postData,
        MediaFilterOptions filter,
        out ExtractedPostContext? unresolvedExternalContext)
    {
        unresolvedExternalContext = null;

        if (postData.ValueKind != JsonValueKind.Object)
            return [];

        var isNsfw = GetBool(postData, "over_18") ?? false;
        if (!filter.MatchesNsfw(isNsfw))
            return [];

        var score = GetInt(postData, "score") ?? 0;
        var createdUnix = GetDouble(postData, "created_utc") ?? 0;
        var createdUtc = createdUnix > 0
            ? DateTimeOffset.FromUnixTimeSeconds((long)createdUnix)
            : DateTimeOffset.UtcNow;

        if (!filter.MatchesPostMetadata(score, createdUtc))
            return [];

        var postId = GetString(postData, "id") ?? "unknown";
        var subreddit = GetString(postData, "subreddit") ?? "reddit";
        var author = GetString(postData, "author") ?? "deleted";
        var title = WebUtility.HtmlDecode(GetString(postData, "title") ?? "Untitled");
        var flairRaw = GetString(postData, "link_flair_text");
        var flair = string.IsNullOrWhiteSpace(flairRaw) ? null : WebUtility.HtmlDecode(flairRaw).Trim();

        if (!filter.MatchesTitleAndFlair(title, flair))
            return [];

        var permalinkRaw = GetString(postData, "permalink") ?? $"/comments/{postId}/";
        var permalink = permalinkRaw.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? permalinkRaw
            : "https://www.reddit.com" + permalinkRaw;

        var meta = new PostMeta(postId, subreddit, author, title, permalink, createdUtc, score, flair, isNsfw);
        var items = ExtractCore(postData, meta);

        // Crosspost fallback: pull actual media from original parent post
        JsonElement effectivePost = postData;
        if (items.Count == 0 &&
            postData.TryGetProperty("crosspost_parent_list", out var crossposts) &&
            crossposts.ValueKind == JsonValueKind.Array &&
            crossposts.GetArrayLength() > 0)
        {
            var parent = crossposts[0];
            if (parent.ValueKind == JsonValueKind.Object)
            {
                effectivePost = parent;
                items = ExtractCore(parent, meta);
            }
        }

        // Check if this post links to an external host that can be resolved to higher-quality media/albums
        var extRawUrl = GetString(effectivePost, "url_overridden_by_dest") ?? GetString(effectivePost, "url");
        var normalizedExtUrl = string.IsNullOrWhiteSpace(extRawUrl) ? null : NormalizeMediaUrl(extRawUrl);

        if (MediaHostResolverRegistry.CanResolve(normalizedExtUrl))
        {
            // Prefer external host resolver for multi-image Imgur albums, RedGifs HD audio, Streamable, Giphy
            unresolvedExternalContext = new ExtractedPostContext(
                postId, subreddit, author, title, permalink, createdUtc, score, isNsfw,
                ExtractThumbnailUrl(effectivePost) ?? ExtractThumbnailUrl(postData),
                normalizedExtUrl,
                flair);
        }

        return ApplyItemFilters(items, filter);
    }

    public static IReadOnlyList<MediaItem> ApplyItemFilters(IEnumerable<MediaItem> items, MediaFilterOptions filter)
    {
        var filtered = new List<MediaItem>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (!filter.MatchesKind(item.Kind))
                continue;

            if (!filter.MatchesDimensions(item.Width, item.Height))
                continue;

            if (seenUrls.Add(item.MediaUrl))
                filtered.Add(item);
        }

        return filtered;
    }

    public static MediaItem CreateFromDirectUrl(string rawUrl)
    {
        var cleanUrl = NormalizeMediaUrl(rawUrl);
        var ext = FileNameHelper.GetExtensionFromUrl(cleanUrl, ".jpg");
        var kind = ext switch
        {
            ".gif" => MediaKind.Gif,
            ".mp4" or ".webm" or ".mov" => MediaKind.Video,
            _ => MediaKind.Image
        };

        var uri = Uri.TryCreate(cleanUrl, UriKind.Absolute, out var parsed) ? parsed : null;
        var baseName = uri is not null
            ? Path.GetFileNameWithoutExtension(uri.AbsolutePath)
            : "direct_media";
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = "direct_media";

        var hash = ComputeShortHash(cleanUrl);
        var fileName = FileNameHelper.BuildSuggestedFileName(hash, baseName, ext);

        return new MediaItem
        {
            UniqueKey = $"direct_{hash}",
            PostId = hash,
            Subreddit = "direct",
            Author = "direct",
            PostTitle = baseName,
            PostPermalink = cleanUrl,
            CreatedUtc = DateTimeOffset.UtcNow,
            Score = 0,
            IsNsfw = false,
            Kind = kind,
            MediaUrl = cleanUrl,
            ThumbnailUrl = kind == MediaKind.Image ? cleanUrl : null,
            FileExtension = ext,
            SuggestedFileName = fileName,
            SourceHost = uri?.Host ?? string.Empty
        };
    }

    private static List<MediaItem> ExtractCore(JsonElement postData, PostMeta meta)
    {
        var results = new List<MediaItem>();

        // 1. Reddit Gallery (is_gallery + gallery_data + media_metadata)
        if (GetBool(postData, "is_gallery") == true &&
            postData.TryGetProperty("gallery_data", out var galleryData) &&
            galleryData.ValueKind == JsonValueKind.Object &&
            galleryData.TryGetProperty("items", out var galleryItems) &&
            galleryItems.ValueKind == JsonValueKind.Array &&
            postData.TryGetProperty("media_metadata", out var metadata) &&
            metadata.ValueKind == JsonValueKind.Object)
        {
            var orderedIds = new List<string>();
            foreach (var gItem in galleryItems.EnumerateArray())
            {
                var mediaId = GetString(gItem, "media_id");
                if (!string.IsNullOrWhiteSpace(mediaId))
                    orderedIds.Add(mediaId);
            }

            var total = orderedIds.Count;
            var index = 0;
            foreach (var mediaId in orderedIds)
            {
                index++;
                if (!metadata.TryGetProperty(mediaId, out var entry) || entry.ValueKind != JsonValueKind.Object)
                    continue;

                var item = BuildMediaMetadataItem(entry, mediaId, meta, MediaKind.GalleryImage, index, total);
                if (item is not null)
                    results.Add(item);
            }

            if (results.Count > 0)
                return results;
        }

        // 2. Reddit Hosted Video (secure_media.reddit_video / media.reddit_video)
        if (TryGetRedditVideoObject(postData, out var redditVideo))
        {
            var item = BuildRedditVideoItem(redditVideo, postData, meta);
            if (item is not null)
            {
                results.Add(item);
                return results;
            }
        }

        // 3. Direct Media URL (i.redd.it, i.imgur.com, catbox, direct image/video/gifv links)
        var rawPostUrl = GetString(postData, "url_overridden_by_dest") ?? GetString(postData, "url");
        if (!string.IsNullOrWhiteSpace(rawPostUrl))
        {
            var decodedUrl = NormalizeMediaUrl(rawPostUrl);
            if (TryBuildDirectPostMedia(decodedUrl, postData, meta, out var directItem) && directItem is not null)
            {
                results.Add(directItem);
                return results;
            }
        }

        // 4. Reddit Video Preview (fallback for Giphy / RedGifs / Imgur GIFV embeds cached by Reddit)
        if (postData.TryGetProperty("preview", out var previewObj) &&
            previewObj.ValueKind == JsonValueKind.Object)
        {
            if (previewObj.TryGetProperty("reddit_video_preview", out var previewVideo) &&
                previewVideo.ValueKind == JsonValueKind.Object)
            {
                var item = BuildRedditVideoItem(previewVideo, postData, meta);
                if (item is not null)
                {
                    results.Add(item);
                    return results;
                }
            }

            // 5. Preview animated MP4 / GIF variants
            if (previewObj.TryGetProperty("images", out var imagesArr) &&
                imagesArr.ValueKind == JsonValueKind.Array &&
                imagesArr.GetArrayLength() > 0)
            {
                var firstImg = imagesArr[0];
                var (srcW, srcH) = ExtractPreviewSourceDimensions(firstImg);

                if (firstImg.TryGetProperty("variants", out var variants) &&
                    variants.ValueKind == JsonValueKind.Object)
                {
                    var mp4VariantUrl = GetNestedString(variants, "mp4", "source", "url");
                    if (!string.IsNullOrWhiteSpace(mp4VariantUrl))
                    {
                        var clean = NormalizeMediaUrl(mp4VariantUrl);
                        results.Add(new MediaItem
                        {
                            UniqueKey = $"{meta.PostId}_0",
                            PostId = meta.PostId,
                            Subreddit = meta.Subreddit,
                            Author = meta.Author,
                            PostTitle = meta.Title,
                            PostPermalink = meta.Permalink,
                            CreatedUtc = meta.CreatedUtc,
                            Score = meta.Score,
                            Flair = meta.Flair,
                            IsNsfw = meta.IsNsfw,
                            Kind = MediaKind.Gif,
                            MediaUrl = clean,
                            HasAudio = false,
                            ThumbnailUrl = ExtractThumbnailUrl(postData),
                            Width = srcW,
                            Height = srcH,
                            FileExtension = ".mp4",
                            SuggestedFileName = FileNameHelper.BuildSuggestedFileName(meta.PostId, meta.Title, ".mp4"),
                            SourceHost = ExtractHost(clean)
                        });
                        return results;
                    }

                    var gifVariantUrl = GetNestedString(variants, "gif", "source", "url");
                    if (!string.IsNullOrWhiteSpace(gifVariantUrl))
                    {
                        var clean = NormalizeMediaUrl(gifVariantUrl);
                        results.Add(new MediaItem
                        {
                            UniqueKey = $"{meta.PostId}_0",
                            PostId = meta.PostId,
                            Subreddit = meta.Subreddit,
                            Author = meta.Author,
                            PostTitle = meta.Title,
                            PostPermalink = meta.Permalink,
                            CreatedUtc = meta.CreatedUtc,
                            Score = meta.Score,
                            Flair = meta.Flair,
                            IsNsfw = meta.IsNsfw,
                            Kind = MediaKind.Gif,
                            MediaUrl = clean,
                            HasAudio = false,
                            ThumbnailUrl = ExtractThumbnailUrl(postData),
                            Width = srcW,
                            Height = srcH,
                            FileExtension = ".gif",
                            SuggestedFileName = FileNameHelper.BuildSuggestedFileName(meta.PostId, meta.Title, ".gif"),
                            SourceHost = ExtractHost(clean)
                        });
                        return results;
                    }
                }

                // 6. Post explicitly hinted as "image"
                var postHint = GetString(postData, "post_hint");
                if (string.Equals(postHint, "image", StringComparison.OrdinalIgnoreCase))
                {
                    var sourceUrl = GetNestedString(firstImg, "source", "url");
                    if (!string.IsNullOrWhiteSpace(sourceUrl))
                    {
                        var clean = NormalizeMediaUrl(sourceUrl);
                        var ext = FileNameHelper.GetExtensionFromUrl(clean, ".jpg");
                        results.Add(new MediaItem
                        {
                            UniqueKey = $"{meta.PostId}_0",
                            PostId = meta.PostId,
                            Subreddit = meta.Subreddit,
                            Author = meta.Author,
                            PostTitle = meta.Title,
                            PostPermalink = meta.Permalink,
                            CreatedUtc = meta.CreatedUtc,
                            Score = meta.Score,
                            Flair = meta.Flair,
                            IsNsfw = meta.IsNsfw,
                            Kind = ext == ".gif" ? MediaKind.Gif : MediaKind.Image,
                            MediaUrl = clean,
                            ThumbnailUrl = ExtractThumbnailUrl(postData) ?? clean,
                            Width = srcW,
                            Height = srcH,
                            FileExtension = ext,
                            SuggestedFileName = FileNameHelper.BuildSuggestedFileName(meta.PostId, meta.Title, ext),
                            SourceHost = ExtractHost(clean)
                        });
                        return results;
                    }
                }
            }
        }

        // 7. Inline media embedded inside self-posts (media_metadata without is_gallery)
        if (postData.TryGetProperty("media_metadata", out var inlineMeta) &&
            inlineMeta.ValueKind == JsonValueKind.Object)
        {
            var props = inlineMeta.EnumerateObject().ToList();
            var total = props.Count;
            var idx = 0;
            foreach (var prop in props)
            {
                idx++;
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var kind = total > 1 ? MediaKind.GalleryImage : MediaKind.Image;
                var item = BuildMediaMetadataItem(prop.Value, prop.Name, meta, kind, idx, total);
                if (item is not null)
                    results.Add(item);
            }
        }

        return results;
    }

    private static MediaItem? BuildMediaMetadataItem(
        JsonElement entry,
        string mediaId,
        PostMeta meta,
        MediaKind kind,
        int index,
        int total)
    {
        var status = GetString(entry, "status");
        if (!string.Equals(status, "valid", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!entry.TryGetProperty("s", out var source) || source.ValueKind != JsonValueKind.Object)
            return null;

        var rawUrl = GetString(source, "u") ?? GetString(source, "gif") ?? GetString(source, "mp4");
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        var width = GetInt(source, "x");
        var height = GetInt(source, "y");

        var cleanUrl = NormalizeMediaUrl(rawUrl);
        var mime = GetString(entry, "m");
        var ext = FileNameHelper.GetExtensionFromUrl(cleanUrl, FileNameHelper.GetExtensionFromMime(mime, ".jpg"));

        string? thumbUrl = null;
        if (entry.TryGetProperty("p", out var previews) && previews.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in previews.EnumerateArray())
            {
                var u = GetString(p, "u");
                var x = GetDouble(p, "x") ?? 0;
                if (!string.IsNullOrWhiteSpace(u))
                {
                    thumbUrl = NormalizeMediaUrl(u);
                    if (x >= 160) break;
                }
            }
        }

        thumbUrl ??= ext is ".jpg" or ".png" or ".webp" ? cleanUrl : null;

        return new MediaItem
        {
            UniqueKey = $"{meta.PostId}_{index}_{mediaId}",
            PostId = meta.PostId,
            Subreddit = meta.Subreddit,
            Author = meta.Author,
            PostTitle = meta.Title,
            PostPermalink = meta.Permalink,
            CreatedUtc = meta.CreatedUtc,
            Score = meta.Score,
            Flair = meta.Flair,
            IsNsfw = meta.IsNsfw,
            Kind = kind,
            MediaUrl = cleanUrl,
            ThumbnailUrl = thumbUrl,
            Width = width,
            Height = height,
            GalleryIndex = index,
            GalleryTotal = total,
            FileExtension = ext,
            SuggestedFileName = FileNameHelper.BuildSuggestedFileName(meta.PostId, meta.Title, ext, index, total),
            SourceHost = ExtractHost(cleanUrl)
        };
    }

    private static bool TryGetRedditVideoObject(JsonElement postData, out JsonElement videoObj)
    {
        if (postData.TryGetProperty("secure_media", out var secMedia) &&
            secMedia.ValueKind == JsonValueKind.Object &&
            secMedia.TryGetProperty("reddit_video", out videoObj) &&
            videoObj.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        if (postData.TryGetProperty("media", out var media) &&
            media.ValueKind == JsonValueKind.Object &&
            media.TryGetProperty("reddit_video", out videoObj) &&
            videoObj.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        videoObj = default;
        return false;
    }

    private static MediaItem? BuildRedditVideoItem(JsonElement videoObj, JsonElement postData, PostMeta meta)
    {
        var fallbackUrl = NormalizeOptionalUrl(GetString(videoObj, "fallback_url"));
        var dashUrl = NormalizeOptionalUrl(GetString(videoObj, "dash_url"));
        var hlsUrl = NormalizeOptionalUrl(GetString(videoObj, "hls_url"));

        var primaryUrl = fallbackUrl ?? dashUrl ?? hlsUrl;
        if (string.IsNullOrWhiteSpace(primaryUrl))
            return null;

        var isGif = GetBool(videoObj, "is_gif") ?? false;
        var hasAudio = isGif ? false : GetBool(videoObj, "has_audio");
        var width = GetInt(videoObj, "width");
        var height = GetInt(videoObj, "height");

        return new MediaItem
        {
            UniqueKey = $"{meta.PostId}_video",
            PostId = meta.PostId,
            Subreddit = meta.Subreddit,
            Author = meta.Author,
            PostTitle = meta.Title,
            PostPermalink = meta.Permalink,
            CreatedUtc = meta.CreatedUtc,
            Score = meta.Score,
            Flair = meta.Flair,
            IsNsfw = meta.IsNsfw,
            Kind = isGif ? MediaKind.Gif : MediaKind.Video,
            MediaUrl = primaryUrl,
            DashManifestUrl = dashUrl,
            HlsManifestUrl = hlsUrl,
            HasAudio = hasAudio,
            ThumbnailUrl = ExtractThumbnailUrl(postData),
            Width = width,
            Height = height,
            FileExtension = ".mp4",
            SuggestedFileName = FileNameHelper.BuildSuggestedFileName(meta.PostId, meta.Title, ".mp4"),
            SourceHost = ExtractHost(primaryUrl)
        };
    }

    private static bool TryBuildDirectPostMedia(
        string cleanUrl,
        JsonElement postData,
        PostMeta meta,
        out MediaItem? item)
    {
        item = null;
        if (!Uri.TryCreate(cleanUrl, UriKind.Absolute, out var uri))
            return false;

        var host = uri.Host.ToLowerInvariant();
        var ext = Path.GetExtension(uri.AbsolutePath);

        var (previewW, previewH) = ExtractPostPreviewDimensions(postData);

        // Convert Imgur .gifv HTML wrapper to direct .mp4
        if (ext.Equals(".gifv", StringComparison.OrdinalIgnoreCase) &&
            host.Contains("imgur.com", StringComparison.OrdinalIgnoreCase))
        {
            var mp4Url = cleanUrl[..^5] + ".mp4";
            item = new MediaItem
            {
                UniqueKey = $"{meta.PostId}_0",
                PostId = meta.PostId,
                Subreddit = meta.Subreddit,
                Author = meta.Author,
                PostTitle = meta.Title,
                PostPermalink = meta.Permalink,
                CreatedUtc = meta.CreatedUtc,
                Score = meta.Score,
                IsNsfw = meta.IsNsfw,
                Kind = MediaKind.Gif,
                MediaUrl = mp4Url,
                HasAudio = false,
                ThumbnailUrl = ExtractThumbnailUrl(postData),
                Width = previewW,
                Height = previewH,
                FileExtension = ".mp4",
                SuggestedFileName = FileNameHelper.BuildSuggestedFileName(meta.PostId, meta.Title, ".mp4"),
                SourceHost = host
            };
            return true;
        }

        var isKnownMediaExt = !string.IsNullOrEmpty(ext) && DirectMediaExtensions.Contains(ext);
        var isDirectHost = DirectImageHosts.Contains(host);

        if (!isKnownMediaExt && !isDirectHost)
            return false;

        var normalizedExt = FileNameHelper.GetExtensionFromUrl(cleanUrl, ".jpg");
        var kind = normalizedExt switch
        {
            ".gif" => MediaKind.Gif,
            _ when VideoExtensions.Contains(normalizedExt) => MediaKind.Video,
            _ => MediaKind.Image
        };

        item = new MediaItem
        {
            UniqueKey = $"{meta.PostId}_0",
            PostId = meta.PostId,
            Subreddit = meta.Subreddit,
            Author = meta.Author,
            PostTitle = meta.Title,
            PostPermalink = meta.Permalink,
            CreatedUtc = meta.CreatedUtc,
            Score = meta.Score,
            Flair = meta.Flair,
            IsNsfw = meta.IsNsfw,
            Kind = kind,
            MediaUrl = cleanUrl,
            ThumbnailUrl = ExtractThumbnailUrl(postData) ?? (kind == MediaKind.Image ? cleanUrl : null),
            Width = previewW,
            Height = previewH,
            FileExtension = normalizedExt,
            SuggestedFileName = FileNameHelper.BuildSuggestedFileName(meta.PostId, meta.Title, normalizedExt),
            SourceHost = host
        };
        return true;
    }

    private static (int? Width, int? Height) ExtractPostPreviewDimensions(JsonElement postData)
    {
        if (postData.TryGetProperty("preview", out var preview) &&
            preview.ValueKind == JsonValueKind.Object &&
            preview.TryGetProperty("images", out var images) &&
            images.ValueKind == JsonValueKind.Array &&
            images.GetArrayLength() > 0)
        {
            return ExtractPreviewSourceDimensions(images[0]);
        }

        return (null, null);
    }

    private static (int? Width, int? Height) ExtractPreviewSourceDimensions(JsonElement imgObj)
    {
        if (imgObj.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object)
        {
            return (GetInt(src, "width"), GetInt(src, "height"));
        }

        return (null, null);
    }

    private static string? ExtractThumbnailUrl(JsonElement postData)
    {
        if (postData.TryGetProperty("preview", out var preview) &&
            preview.ValueKind == JsonValueKind.Object &&
            preview.TryGetProperty("images", out var images) &&
            images.ValueKind == JsonValueKind.Array &&
            images.GetArrayLength() > 0)
        {
            var first = images[0];
            if (first.TryGetProperty("resolutions", out var resolutions) &&
                resolutions.ValueKind == JsonValueKind.Array)
            {
                string? candidate = null;
                foreach (var res in resolutions.EnumerateArray())
                {
                    var u = GetString(res, "url");
                    var width = GetDouble(res, "width") ?? 0;
                    if (!string.IsNullOrWhiteSpace(u))
                    {
                        candidate = NormalizeMediaUrl(u);
                        if (width >= 160)
                            return candidate;
                    }
                }

                if (candidate is not null)
                    return candidate;
            }
        }

        var thumb = GetString(postData, "thumbnail");
        if (!string.IsNullOrWhiteSpace(thumb) &&
            (thumb.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             thumb.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return NormalizeMediaUrl(thumb);
        }

        return null;
    }

    internal static string NormalizeMediaUrl(string raw)
    {
        var decoded = WebUtility.HtmlDecode(raw).Trim();
        if (decoded.StartsWith("//", StringComparison.Ordinal))
            decoded = "https:" + decoded;

        return decoded;
    }

    private static string? NormalizeOptionalUrl(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : NormalizeMediaUrl(raw);

    private static string ExtractHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;

    private static string? GetString(JsonElement obj, string property)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(property, out var val) &&
            val.ValueKind == JsonValueKind.String)
        {
            return val.GetString();
        }
        return null;
    }

    private static bool? GetBool(JsonElement obj, string property)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(property, out var val))
        {
            if (val.ValueKind == JsonValueKind.True) return true;
            if (val.ValueKind == JsonValueKind.False) return false;
        }
        return null;
    }

    private static int? GetInt(JsonElement obj, string property)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(property, out var val) &&
            val.ValueKind == JsonValueKind.Number &&
            val.TryGetInt32(out var i))
        {
            return i;
        }
        return null;
    }

    private static double? GetDouble(JsonElement obj, string property)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(property, out var val) &&
            val.ValueKind == JsonValueKind.Number &&
            val.TryGetDouble(out var d))
        {
            return d;
        }
        return null;
    }

    private static string? GetNestedString(JsonElement obj, params string[] path)
    {
        var current = obj;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                return null;
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private static string ComputeShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..10].ToLowerInvariant();
    }

    private sealed record PostMeta(
        string PostId,
        string Subreddit,
        string Author,
        string Title,
        string Permalink,
        DateTimeOffset CreatedUtc,
        int Score,
        string? Flair,
        bool IsNsfw);
}
