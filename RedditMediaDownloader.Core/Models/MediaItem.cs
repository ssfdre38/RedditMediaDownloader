namespace RedditMediaDownloader.Core.Models;

public sealed class MediaFilterOptions
{
    public bool IncludeImages { get; set; } = true;
    public bool IncludeGalleries { get; set; } = true;
    public bool IncludeVideos { get; set; } = true;
    public NsfwFilter NsfwFilter { get; set; } = NsfwFilter.All;
    public int? MinScore { get; set; }
    public int? MaxAgeDays { get; set; }
    public int? MinWidth { get; set; }
    public int? MinHeight { get; set; }
    public OrientationFilter OrientationFilter { get; set; } = OrientationFilter.Any;
    public string? IncludeKeywords { get; set; }
    public string? ExcludeKeywords { get; set; }
    public string? FlairFilter { get; set; }

    public bool MatchesTitleAndFlair(string title, string? flair)
    {
        var combined = string.IsNullOrWhiteSpace(flair) ? title : $"{title} {flair}";

        if (!string.IsNullOrWhiteSpace(IncludeKeywords))
        {
            var terms = SplitTerms(IncludeKeywords);
            if (terms.Length > 0 && !terms.Any(t => combined.Contains(t, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(ExcludeKeywords))
        {
            var terms = SplitTerms(ExcludeKeywords);
            if (terms.Any(t => combined.Contains(t, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(FlairFilter))
        {
            var flairs = SplitTerms(FlairFilter);
            if (flairs.Length > 0)
            {
                if (string.IsNullOrWhiteSpace(flair))
                    return false;
                if (!flairs.Any(f => flair.Contains(f, StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
        }

        return true;
    }

    private static string[] SplitTerms(string raw) =>
        raw.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public bool MatchesKind(MediaKind kind) => kind switch
    {
        MediaKind.Image => IncludeImages,
        MediaKind.GalleryImage => IncludeGalleries,
        MediaKind.Video => IncludeVideos,
        MediaKind.Gif => IncludeVideos || IncludeImages,
        _ => true
    };

    public bool MatchesNsfw(bool isNsfw) => NsfwFilter switch
    {
        NsfwFilter.All => true,
        NsfwFilter.SfwOnly => !isNsfw,
        NsfwFilter.NsfwOnly => isNsfw,
        _ => true
    };

    public bool MatchesPostMetadata(int score, DateTimeOffset createdUtc)
    {
        if (MinScore is int minScore && score < minScore)
            return false;

        if (MaxAgeDays is int maxDays && maxDays > 0)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-maxDays);
            if (createdUtc > DateTimeOffset.UnixEpoch && createdUtc < cutoff)
                return false;
        }

        return true;
    }

    public bool MatchesDimensions(int? width, int? height)
    {
        if (width is null or <= 0 || height is null or <= 0)
            return true; // Unknown dimensions pass pre-filter

        if (MinWidth is int minW && width.Value < minW)
            return false;

        if (MinHeight is int minH && height.Value < minH)
            return false;

        return OrientationFilter switch
        {
            OrientationFilter.Landscape => width.Value > height.Value,
            OrientationFilter.Portrait => height.Value > width.Value,
            OrientationFilter.Square => Math.Abs(width.Value - height.Value) <= Math.Max(width.Value, height.Value) * 0.08,
            _ => true
        };
    }
}

public sealed class MediaItem
{
    public required string UniqueKey { get; init; }
    public required string PostId { get; init; }
    public required string Subreddit { get; init; }
    public required string Author { get; init; }
    public required string PostTitle { get; init; }
    public required string PostPermalink { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public int Score { get; init; }
    public string? Flair { get; init; }
    public bool IsNsfw { get; init; }
    public required MediaKind Kind { get; init; }
    public required string MediaUrl { get; init; }
    public string? DashManifestUrl { get; init; }
    public string? HlsManifestUrl { get; init; }
    public string? AudioUrl { get; init; }
    public bool? HasAudio { get; init; }
    public string? ThumbnailUrl { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int GalleryIndex { get; init; }
    public int GalleryTotal { get; init; }
    public required string FileExtension { get; init; }
    public required string SuggestedFileName { get; init; }
    public string SourceHost { get; init; } = string.Empty;

    /// <summary>
    /// Tracks how this item was discovered (e.g. User profile scrape vs Subreddit scrape vs Personal feed)
    /// so user downloads stay grouped inside u_&lt;username&gt; instead of scattering across subreddit folders.
    /// </summary>
    public SourceMode? SourceOriginKind { get; set; }
    public string? SourceOriginName { get; set; }

    public bool IsPartOfMultiItemGallery => GalleryTotal > 1;
}

public sealed class WatchlistEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public SourceMode SourceMode { get; set; } = SourceMode.Subreddit;
    public string Target { get; set; } = string.Empty;
    public RedditSort Sort { get; set; } = RedditSort.New;
    public RedditTimeframe Timeframe { get; set; } = RedditTimeframe.All;
    public int Limit { get; set; } = 100;
    public bool IsUnlimited { get; set; }
    public bool DeepSweep { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? LastSyncedUtc { get; set; }
    public int LastMediaFound { get; set; }

    public string DisplayLabel => SourceMode switch
    {
        SourceMode.Subreddit => $"r/{Target}",
        SourceMode.User => $"u/{Target}",
        _ => Target
    };
}

public sealed record ScanProgress(
    string Message,
    int PostsScanned,
    int MediaFound,
    int TargetIndex = 0,
    int TargetTotal = 0);

public sealed record DownloadItemProgress(
    string UniqueKey,
    DownloadStatus Status,
    double ProgressPercent,
    long BytesDownloaded,
    long? TotalBytes,
    string StatusText,
    string? LocalFilePath = null,
    string? ErrorMessage = null);

public sealed record TransferTelemetry(
    double BytesPerSecond,
    long TotalBytesTransferred,
    int ActiveWorkers,
    TimeSpan? EstimatedRemaining);
