using System.Text.RegularExpressions;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.Core.Services;

public enum ParsedTargetKind
{
    Unknown,
    Post,
    ShareLink,
    VRedditLink,
    DirectMedia,
    ExternalHost,
    Subreddit,
    User
}

public sealed record ParsedRedditTarget(
    ParsedTargetKind Kind,
    string RawInput,
    string? PostId = null,
    string? Subreddit = null,
    string? Username = null,
    string? Url = null,
    RedditSort? Sort = null,
    RedditTimeframe? Timeframe = null);

public static partial class RedditUrlParser
{
    private static readonly HashSet<string> RedditHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "reddit.com", "www.reddit.com", "old.reddit.com", "new.reddit.com",
        "np.reddit.com", "m.reddit.com", "sh.reddit.com", "oauth.reddit.com"
    };

    private static readonly HashSet<string> DirectMediaHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "i.redd.it", "preview.redd.it", "external-preview.redd.it", "i.imgur.com", "files.catbox.moe", "litter.catbox.moe"
    };

    private static readonly HashSet<string> DirectMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".gifv", ".webp", ".mp4", ".webm", ".mov", ".avif"
    };

    [GeneratedRegex(@"^/?r/(?<sub>[A-Za-z0-9_]+)(?:/(?<sort>hot|new|top|rising))?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ShorthandSubredditRegex();

    [GeneratedRegex(@"^/?(?:u|user)/(?<user>[A-Za-z0-9_\-]+)(?:/(?:submitted|posts))?(?:/(?<sort>hot|new|top))?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ShorthandUserRegex();

    [GeneratedRegex(@"^/r/(?<sub>[A-Za-z0-9_]+)/comments/(?<id>[A-Za-z0-9]+)(?:/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SubredditCommentPathRegex();

    [GeneratedRegex(@"^/(?:u|user)/(?<user>[A-Za-z0-9_\-]+)/comments/(?<id>[A-Za-z0-9]+)(?:/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex UserCommentPathRegex();

    [GeneratedRegex(@"^/comments/(?<id>[A-Za-z0-9]+)(?:/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DirectCommentPathRegex();

    [GeneratedRegex(@"^/gallery/(?<id>[A-Za-z0-9]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex GalleryPathRegex();

    [GeneratedRegex(@"^/(?:r/[A-Za-z0-9_]+|(?:u|user)/[A-Za-z0-9_\-]+)/s/[A-Za-z0-9]+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ShareLinkPathRegex();

    [GeneratedRegex(@"^/r/(?<sub>[A-Za-z0-9_]+)(?:/(?<sort>hot|new|top|rising))?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SubredditUrlPathRegex();

    [GeneratedRegex(@"^/(?:u|user)/(?<user>[A-Za-z0-9_\-]+)(?:/(?:submitted|posts|overview))?(?:/(?<sort>hot|new|top))?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex UserUrlPathRegex();

    [GeneratedRegex(@"^/(?<id>[A-Za-z0-9]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ShortIdPathRegex();

    public static IReadOnlyList<string> SplitBatchInput(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return [];

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var lines = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var trimmedLine = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmedLine) || trimmedLine.StartsWith('#'))
                continue;

            var tokens = trimmedLine.Split([' ', '\t', ',', ';'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                var cleaned = token.Trim().Trim('<', '>', '"', '\'');
                if (cleaned.Length == 0) continue;
                if (seen.Add(cleaned))
                    results.Add(cleaned);
            }
        }

        return results;
    }

    public static ParsedRedditTarget Parse(string rawInput)
    {
        var input = rawInput.Trim();
        if (string.IsNullOrWhiteSpace(input))
            return new ParsedRedditTarget(ParsedTargetKind.Unknown, rawInput);

        // Shorthand r/subreddit or u/user
        var subShort = ShorthandSubredditRegex().Match(input);
        if (subShort.Success)
        {
            return new ParsedRedditTarget(
                ParsedTargetKind.Subreddit,
                rawInput,
                Subreddit: subShort.Groups["sub"].Value,
                Sort: TryParseSort(subShort.Groups["sort"].Value));
        }

        var userShort = ShorthandUserRegex().Match(input);
        if (userShort.Success)
        {
            return new ParsedRedditTarget(
                ParsedTargetKind.User,
                rawInput,
                Username: userShort.Groups["user"].Value,
                Sort: TryParseSort(userShort.Groups["sort"].Value));
        }

        // Normalize scheme if user pasted "reddit.com/..." or "redd.it/..."
        var normalized = input;
        if (!normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (normalized.Contains('.') && normalized.Contains('/'))
            {
                normalized = "https://" + normalized;
            }
            else
            {
                return new ParsedRedditTarget(ParsedTargetKind.Unknown, rawInput);
            }
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
            return new ParsedRedditTarget(ParsedTargetKind.Unknown, rawInput);

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;

        // Direct media hosts
        if (DirectMediaHosts.Contains(host))
        {
            return new ParsedRedditTarget(ParsedTargetKind.DirectMedia, rawInput, Url: uri.ToString());
        }

        // v.redd.it
        if (host == "v.redd.it")
        {
            var ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && DirectMediaExtensions.Contains(ext))
                return new ParsedRedditTarget(ParsedTargetKind.DirectMedia, rawInput, Url: uri.ToString());

            return new ParsedRedditTarget(ParsedTargetKind.VRedditLink, rawInput, Url: uri.ToString());
        }

        // redd.it short links
        if (host is "redd.it" or "www.redd.it")
        {
            var m = ShortIdPathRegex().Match(path);
            if (m.Success)
                return new ParsedRedditTarget(ParsedTargetKind.Post, rawInput, PostId: m.Groups["id"].Value, Url: uri.ToString());
        }

        // Standard Reddit hosts
        if (RedditHosts.Contains(host))
        {
            var mSubPost = SubredditCommentPathRegex().Match(path);
            if (mSubPost.Success)
            {
                return new ParsedRedditTarget(
                    ParsedTargetKind.Post,
                    rawInput,
                    PostId: mSubPost.Groups["id"].Value,
                    Subreddit: mSubPost.Groups["sub"].Value,
                    Url: uri.ToString());
            }

            var mUserPost = UserCommentPathRegex().Match(path);
            if (mUserPost.Success)
            {
                return new ParsedRedditTarget(
                    ParsedTargetKind.Post,
                    rawInput,
                    PostId: mUserPost.Groups["id"].Value,
                    Username: mUserPost.Groups["user"].Value,
                    Url: uri.ToString());
            }

            var mDirectPost = DirectCommentPathRegex().Match(path);
            if (mDirectPost.Success)
            {
                return new ParsedRedditTarget(
                    ParsedTargetKind.Post,
                    rawInput,
                    PostId: mDirectPost.Groups["id"].Value,
                    Url: uri.ToString());
            }

            var mGallery = GalleryPathRegex().Match(path);
            if (mGallery.Success)
            {
                return new ParsedRedditTarget(
                    ParsedTargetKind.Post,
                    rawInput,
                    PostId: mGallery.Groups["id"].Value,
                    Url: uri.ToString());
            }

            if (ShareLinkPathRegex().IsMatch(path))
            {
                return new ParsedRedditTarget(ParsedTargetKind.ShareLink, rawInput, Url: uri.ToString());
            }

            var timeframe = TryParseTimeframeFromQuery(uri.Query);

            var mSub = SubredditUrlPathRegex().Match(path);
            if (mSub.Success)
            {
                return new ParsedRedditTarget(
                    ParsedTargetKind.Subreddit,
                    rawInput,
                    Subreddit: mSub.Groups["sub"].Value,
                    Url: uri.ToString(),
                    Sort: TryParseSort(mSub.Groups["sort"].Value),
                    Timeframe: timeframe);
            }

            var mUser = UserUrlPathRegex().Match(path);
            if (mUser.Success)
            {
                return new ParsedRedditTarget(
                    ParsedTargetKind.User,
                    rawInput,
                    Username: mUser.Groups["user"].Value,
                    Url: uri.ToString(),
                    Sort: TryParseSort(mUser.Groups["sort"].Value),
                    Timeframe: timeframe);
            }
        }

        // Supported external media hosts (Imgur albums/pages, RedGifs, Streamable, Giphy)
        if (MediaHostResolverRegistry.CanResolve(uri.ToString()))
        {
            return new ParsedRedditTarget(ParsedTargetKind.ExternalHost, rawInput, Url: uri.ToString());
        }

        // Any direct image/video URL from another host
        var urlExt = Path.GetExtension(path);
        if (!string.IsNullOrEmpty(urlExt) && DirectMediaExtensions.Contains(urlExt))
        {
            return new ParsedRedditTarget(ParsedTargetKind.DirectMedia, rawInput, Url: uri.ToString());
        }

        return new ParsedRedditTarget(ParsedTargetKind.Unknown, rawInput, Url: uri.ToString());
    }

    public static string NormalizeSubreddit(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var trimmed = input.Trim();
        var parsed = Parse(trimmed);
        if (parsed.Kind == ParsedTargetKind.Subreddit && !string.IsNullOrWhiteSpace(parsed.Subreddit))
            return parsed.Subreddit;

        if (trimmed.StartsWith("/r/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[3..];
        else if (trimmed.StartsWith("r/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];

        return trimmed.Trim('/').Split('/')[0].Trim();
    }

    public static string NormalizeUsername(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var trimmed = input.Trim();
        var parsed = Parse(trimmed);
        if (parsed.Kind == ParsedTargetKind.User && !string.IsNullOrWhiteSpace(parsed.Username))
            return parsed.Username;

        if (trimmed.StartsWith("/u/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[3..];
        else if (trimmed.StartsWith("u/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];
        else if (trimmed.StartsWith("/user/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[6..];
        else if (trimmed.StartsWith("user/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[5..];

        return trimmed.Trim('/').Split('/')[0].Trim();
    }

    private static RedditSort? TryParseSort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.ToLowerInvariant() switch
        {
            "hot" => RedditSort.Hot,
            "new" => RedditSort.New,
            "top" => RedditSort.Top,
            "rising" => RedditSort.Rising,
            _ => null
        };
    }

    private static RedditTimeframe? TryParseTimeframeFromQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals("t", StringComparison.OrdinalIgnoreCase))
            {
                return kv[1].ToLowerInvariant() switch
                {
                    "hour" => RedditTimeframe.Hour,
                    "day" => RedditTimeframe.Day,
                    "week" => RedditTimeframe.Week,
                    "month" => RedditTimeframe.Month,
                    "year" => RedditTimeframe.Year,
                    "all" => RedditTimeframe.All,
                    _ => null
                };
            }
        }

        return null;
    }
}
