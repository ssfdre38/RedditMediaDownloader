using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.Core.Services;

public static partial class FileNameHelper
{
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> KnownMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".mp4", ".webm", ".mov", ".avif", ".bmp"
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    public static string SanitizeSegment(string? input, string fallback = "untitled", int maxLength = 64, int maxUtf8Bytes = 120)
    {
        if (string.IsNullOrWhiteSpace(input))
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);

        // Iterate by valid Unicode scalar values (Rune) so unpaired UTF-16 surrogates
        // can NEVER pass through (Linux/Samba SMB rejects lone surrogates with Win32 582).
        for (var i = 0; i < input.Length; )
        {
            if (!Rune.TryGetRuneAt(input, i, out var rune))
            {
                // Unpaired surrogate code unit — drop it cleanly
                i++;
                continue;
            }

            i += rune.Utf16SequenceLength;
            var val = rune.Value;

            // Drop C0/DEL/C1 control chars and Unicode noncharacters (0xFDD0-0xFDEF, *FFFE, *FFFF)
            if (val < 0x20 || val == 0x7F || (val >= 0x80 && val <= 0x9F) ||
                (val >= 0xFDD0 && val <= 0xFDEF) || (val & 0xFFFE) == 0xFFFE)
            {
                sb.Append(' ');
                continue;
            }

            // Drop invisible format / BiDi override / zero-width / variation selector characters
            // and unassigned/private-use/surrogate categories that SMB/NAS filesystems may reject
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }

            // Replace Windows & SMB illegal filename punctuation
            if (val <= 0x7F && (Array.IndexOf(invalid, (char)val) >= 0 ||
                val is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'))
            {
                sb.Append(' ');
                continue;
            }

            sb.Append(rune.ToString());
        }

        var cleaned = MultiWhitespaceRegex().Replace(sb.ToString(), " ").Trim();
        cleaned = cleaned.Trim('.', ' ');

        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = fallback;

        // Truncate cleanly on whole Unicode scalar (Rune) boundaries so we NEVER slice an emoji
        // surrogate pair in half AND stay safely under Linux/Samba's 255-byte NAME_MAX limit.
        cleaned = TruncateOnRuneBoundary(cleaned, maxLength, maxUtf8Bytes).TrimEnd('.', ' ');

        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = fallback;

        if (ReservedWindowsNames.Contains(cleaned))
            cleaned = "_" + cleaned;

        return cleaned;
    }

    public static string SanitizeAsciiSegment(string? input, string fallback = "media", int maxLength = 48)
    {
        if (string.IsNullOrWhiteSpace(input))
            return fallback;

        var sb = new StringBuilder(Math.Min(input.Length, maxLength));
        foreach (var ch in input)
        {
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '_' or '-')
                sb.Append(ch);
            else if (ch == ' ' && sb.Length > 0 && sb[^1] != '_')
                sb.Append('_');

            if (sb.Length >= maxLength)
                break;
        }

        var result = sb.ToString().Trim('_', '-', '.');
        if (string.IsNullOrWhiteSpace(result))
            result = fallback;
        if (ReservedWindowsNames.Contains(result))
            result = "_" + result;
        return result;
    }

    private static string TruncateOnRuneBoundary(string text, int maxUtf16Chars, int maxUtf8Bytes)
    {
        var charCount = 0;
        var byteCount = 0;
        var sb = new StringBuilder(Math.Min(text.Length, maxUtf16Chars));

        foreach (var rune in text.EnumerateRunes())
        {
            var nextChars = charCount + rune.Utf16SequenceLength;
            var nextBytes = byteCount + rune.Utf8SequenceLength;
            if (nextChars > maxUtf16Chars || nextBytes > maxUtf8Bytes)
                break;

            sb.Append(rune.ToString());
            charCount = nextChars;
            byteCount = nextBytes;
        }

        return sb.ToString();
    }

    public static string GetExtensionFromUrl(string? url, string fallback = ".jpg")
    {
        if (string.IsNullOrWhiteSpace(url))
            return fallback;

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var ext = Path.GetExtension(uri.AbsolutePath);
            if (ext.Equals(".gifv", StringComparison.OrdinalIgnoreCase))
                return ".mp4";

            if (KnownMediaExtensions.Contains(ext))
                return ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ext.ToLowerInvariant();

            if (!string.IsNullOrEmpty(uri.Query))
            {
                var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
                foreach (var pair in query)
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length == 2 && kv[0].Equals("format", StringComparison.OrdinalIgnoreCase))
                    {
                        var fmt = "." + kv[1].ToLowerInvariant();
                        if (fmt == ".pjpg") return ".jpg";
                        if (KnownMediaExtensions.Contains(fmt))
                            return fmt == ".jpeg" ? ".jpg" : fmt;
                    }
                }
            }
        }

        return fallback;
    }

    public static string GetExtensionFromMime(string? mime, string fallback = ".jpg")
    {
        if (string.IsNullOrWhiteSpace(mime))
            return fallback;

        var normalized = mime.Split(';')[0].Trim().ToLowerInvariant();
        return normalized switch
        {
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/avif" => ".avif",
            "video/mp4" => ".mp4",
            "video/webm" => ".webm",
            "video/quicktime" => ".mov",
            _ => fallback
        };
    }

    public static string BuildSuggestedFileName(
        string postId,
        string postTitle,
        string extension,
        int galleryIndex = 0,
        int galleryTotal = 0)
    {
        var safeId = SanitizeSegment(postId, "post", 24);
        var safeTitle = SanitizeSegment(postTitle, "media", 64);
        var ext = NormalizeExtension(extension);

        if (galleryTotal > 1 && galleryIndex > 0)
        {
            var pad = galleryTotal >= 100 ? 3 : 2;
            return $"{safeId}_{safeTitle}_{galleryIndex.ToString().PadLeft(pad, '0')}{ext}";
        }

        return $"{safeId}_{safeTitle}{ext}";
    }

    public static string BuildGalleryFolderName(string postId, string postTitle)
    {
        var safeId = SanitizeSegment(postId, "gallery", 24);
        var safeTitle = SanitizeSegment(postTitle, "gallery", 60);
        return $"{safeId}_{safeTitle}";
    }

    public static string BuildGalleryItemFileName(int galleryIndex, int galleryTotal, string extension)
    {
        var ext = NormalizeExtension(extension);
        var pad = galleryTotal >= 100 ? 3 : 2;
        var idx = Math.Max(1, galleryIndex).ToString().PadLeft(pad, '0');
        return $"{idx}{ext}";
    }

    public static string BuildDestinationPath(AppSettings settings, MediaItem item)
    {
        var root = string.IsNullOrWhiteSpace(settings.OutputDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "RedditMediaDownloader")
            : settings.OutputDirectory;

        var effectiveItem = ApplyWebpTargetExtension(settings, item);
        var safeSub = SanitizeSegment(effectiveItem.Subreddit, "reddit", 40);
        var safeAuthor = SanitizeSegment(
            effectiveItem.SourceOriginKind == SourceMode.User && !string.IsNullOrWhiteSpace(effectiveItem.SourceOriginName)
                ? effectiveItem.SourceOriginName
                : effectiveItem.Author,
            "unknown",
            40);

        // Custom Template Mode
        if (settings.FolderOrganization == FolderOrganization.CustomTemplate &&
            !string.IsNullOrWhiteSpace(settings.CustomPathTemplate))
        {
            return RenderCustomTemplatePath(root, settings.CustomPathTemplate, settings.PutGalleriesInOwnFolder, effectiveItem);
        }

        // Compute base directory:
        // - User downloads stay together in u_<username> when using SmartBySource or when GroupUserDownloadsInUserFolder is enabled
        // - Profile posts (subreddit == "u_<name>") render cleanly as u_<name> instead of r_u_<name>
        string subredditFolderName = effectiveItem.Subreddit.StartsWith("u_", StringComparison.OrdinalIgnoreCase)
            ? $"u_{SanitizeSegment(effectiveItem.Subreddit[2..], safeAuthor, 40)}"
            : $"r_{safeSub}";

        var forceUserFolder =
            effectiveItem.SourceOriginKind == SourceMode.User &&
            settings.GroupUserDownloadsInUserFolder &&
            settings.FolderOrganization is FolderOrganization.SmartBySource or FolderOrganization.BySubreddit or FolderOrganization.ByAuthor;

        string baseDir;
        if (forceUserFolder)
        {
            baseDir = Path.Combine(root, $"u_{safeAuthor}");
        }
        else
        {
            baseDir = settings.FolderOrganization switch
            {
                FolderOrganization.SmartBySource => ResolveSmartBaseDirectory(root, effectiveItem, subredditFolderName, safeAuthor),
                FolderOrganization.BySubreddit => Path.Combine(root, subredditFolderName),
                FolderOrganization.ByAuthor => Path.Combine(root, $"u_{safeAuthor}"),
                FolderOrganization.Flat => root,
                _ => Path.Combine(root, subredditFolderName)
            };
        }

        // Keep multi-item galleries/albums together inside their own subfolder!
        if (effectiveItem.IsPartOfMultiItemGallery && settings.PutGalleriesInOwnFolder)
        {
            var galleryFolder = settings.FolderOrganization == FolderOrganization.Flat
                ? $"{safeSub}_{BuildGalleryFolderName(effectiveItem.PostId, effectiveItem.PostTitle)}"
                : BuildGalleryFolderName(effectiveItem.PostId, effectiveItem.PostTitle);
            var itemFile = BuildGalleryItemFileName(effectiveItem.GalleryIndex, effectiveItem.GalleryTotal, effectiveItem.FileExtension);
            return Path.Combine(baseDir, galleryFolder, itemFile);
        }

        // Re-sanitize SuggestedFileName stem + extension so even items restored from an older
        // pending_queue.json cannot carry unpaired surrogates or invalid extension characters.
        var safeExt = NormalizeExtension(effectiveItem.FileExtension);
        var rawSuggested = effectiveItem.SuggestedFileName ?? string.Empty;
        var rawStem = !string.IsNullOrEmpty(effectiveItem.FileExtension) &&
                      rawSuggested.EndsWith(effectiveItem.FileExtension, StringComparison.OrdinalIgnoreCase)
            ? rawSuggested[..^effectiveItem.FileExtension.Length]
            : rawSuggested.EndsWith(safeExt, StringComparison.OrdinalIgnoreCase)
                ? rawSuggested[..^safeExt.Length]
                : Path.GetFileNameWithoutExtension(rawSuggested);
        var safeStem = string.IsNullOrWhiteSpace(rawStem)
            ? $"{SanitizeSegment(effectiveItem.PostId, "post", 24)}_{SanitizeSegment(effectiveItem.PostTitle, "media", 64)}"
            : SanitizeSegment(rawStem, SanitizeSegment(effectiveItem.PostId, "media", 24), 92, 160);
        var safeFileName = $"{safeStem}{safeExt}";

        var fileName = settings.FolderOrganization == FolderOrganization.Flat
            ? $"{safeSub}_{safeFileName}"
            : safeFileName;

        return Path.Combine(baseDir, fileName);
    }

    private static string ResolveSmartBaseDirectory(string root, MediaItem item, string subredditFolderName, string safeAuthor)
    {
        return item.SourceOriginKind switch
        {
            SourceMode.User => Path.Combine(root, $"u_{safeAuthor}"),
            SourceMode.Personal when !string.IsNullOrWhiteSpace(item.SourceOriginName) =>
                Path.Combine(root, SanitizeSegment(item.SourceOriginName, "personal", 40)),
            SourceMode.Subreddit when !string.IsNullOrWhiteSpace(item.SourceOriginName) =>
                Path.Combine(root, $"r_{SanitizeSegment(item.SourceOriginName, "reddit", 40)}"),
            _ => Path.Combine(root, subredditFolderName)
        };
    }

    private static MediaItem ApplyWebpTargetExtension(AppSettings settings, MediaItem item)
    {
        if (settings.WebpConversionMode == WebpConversionMode.KeepOriginal ||
            !item.FileExtension.Equals(".webp", StringComparison.OrdinalIgnoreCase))
        {
            return item;
        }

        var targetExt = settings.WebpConversionMode == WebpConversionMode.ConvertToPng ? ".png" : ".jpg";
        var newSuggested = Path.ChangeExtension(item.SuggestedFileName, targetExt);
        return new MediaItem
        {
            UniqueKey = item.UniqueKey,
            PostId = item.PostId,
            Subreddit = item.Subreddit,
            Author = item.Author,
            PostTitle = item.PostTitle,
            PostPermalink = item.PostPermalink,
            CreatedUtc = item.CreatedUtc,
            Score = item.Score,
            Flair = item.Flair,
            IsNsfw = item.IsNsfw,
            Kind = item.Kind,
            MediaUrl = item.MediaUrl,
            DashManifestUrl = item.DashManifestUrl,
            HlsManifestUrl = item.HlsManifestUrl,
            AudioUrl = item.AudioUrl,
            HasAudio = item.HasAudio,
            ThumbnailUrl = item.ThumbnailUrl,
            Width = item.Width,
            Height = item.Height,
            GalleryIndex = item.GalleryIndex,
            GalleryTotal = item.GalleryTotal,
            FileExtension = targetExt,
            SuggestedFileName = newSuggested,
            SourceHost = item.SourceHost,
            SourceOriginKind = item.SourceOriginKind,
            SourceOriginName = item.SourceOriginName
        };
    }

    public static string RenderTemplatePreview(string template, bool putGalleriesInOwnFolder, bool asGallery = false)
    {
        var sample = new MediaItem
        {
            UniqueKey = "preview_1",
            PostId = "1abc2de",
            Subreddit = "EarthPorn",
            Author = "trail_hiker",
            PostTitle = "Alpine Sunrise Over Cascade Ridge",
            PostPermalink = "https://www.reddit.com/r/EarthPorn/comments/1abc2de/",
            CreatedUtc = new DateTimeOffset(2026, 7, 14, 10, 0, 0, TimeSpan.Zero),
            Score = 4820,
            Kind = asGallery ? MediaKind.GalleryImage : MediaKind.Image,
            MediaUrl = "https://i.redd.it/sample.jpg",
            GalleryIndex = asGallery ? 1 : 0,
            GalleryTotal = asGallery ? 5 : 0,
            FileExtension = ".jpg",
            SuggestedFileName = BuildSuggestedFileName("1abc2de", "Alpine Sunrise Over Cascade Ridge", ".jpg", asGallery ? 1 : 0, asGallery ? 5 : 0)
        };

        return RenderCustomTemplatePath(@"C:\Media", template, putGalleriesInOwnFolder, sample);
    }

    private static string RenderCustomTemplatePath(string root, string template, bool putGalleriesInOwnFolder, MediaItem item)
    {
        var dt = item.CreatedUtc > DateTimeOffset.UnixEpoch ? item.CreatedUtc.UtcDateTime : DateTime.UtcNow;
        var pad = item.GalleryTotal >= 100 ? 3 : 2;
        var indexToken = item.GalleryTotal > 1 && item.GalleryIndex > 0
            ? item.GalleryIndex.ToString().PadLeft(pad, '0')
            : "01";
        var ext = NormalizeExtension(item.FileExtension);

        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["{subreddit}"] = SanitizeSegment(item.Subreddit, "reddit", 40),
            ["{author}"] = SanitizeSegment(item.Author, "unknown", 40),
            ["{post_id}"] = SanitizeSegment(item.PostId, "post", 24),
            ["{title}"] = SanitizeSegment(item.PostTitle, "media", 60),
            ["{year}"] = dt.ToString("yyyy"),
            ["{month}"] = dt.ToString("MM"),
            ["{day}"] = dt.ToString("dd"),
            ["{score}"] = Math.Max(0, item.Score).ToString(),
            ["{kind}"] = item.Kind.ToString().ToLowerInvariant(),
            ["{index}"] = indexToken,
            ["{ext}"] = ext.TrimStart('.')
        };

        var rawSegments = template.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
            rawSegments = ["{subreddit}", "{post_id}_{title}"];

        var renderedSegments = new List<string>(rawSegments.Length);
        foreach (var rawSeg in rawSegments)
        {
            var seg = rawSeg;
            foreach (var kv in replacements)
                seg = seg.Replace(kv.Key, kv.Value, StringComparison.OrdinalIgnoreCase);

            renderedSegments.Add(SanitizeSegment(seg, "item", 80));
        }

        // If multi-item gallery and PutGalleriesInOwnFolder is on, turn the final segment into a folder and put 01.ext inside!
        if (item.IsPartOfMultiItemGallery && putGalleriesInOwnFolder)
        {
            var galleryDir = Path.Combine([root, .. renderedSegments]);
            var galleryFile = BuildGalleryItemFileName(item.GalleryIndex, item.GalleryTotal, ext);
            return Path.Combine(galleryDir, galleryFile);
        }

        var last = renderedSegments[^1];
        if (item.IsPartOfMultiItemGallery && !template.Contains("{index}", StringComparison.OrdinalIgnoreCase))
            last = $"{last}_{indexToken}";

        if (!last.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            last += ext;

        renderedSegments[^1] = last;
        return Path.Combine([root, .. renderedSegments]);
    }

    public static string BuildAsciiFallbackDestinationPath(string originalDestPath, MediaItem item, AppSettings settings)
    {
        var ext = NormalizeExtension(item.FileExtension);
        if (settings.WebpConversionMode != WebpConversionMode.KeepOriginal &&
            ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
        {
            ext = settings.WebpConversionMode == WebpConversionMode.ConvertToPng ? ".png" : ".jpg";
        }

        var dir = Path.GetDirectoryName(originalDestPath);
        if (string.IsNullOrWhiteSpace(dir))
            dir = settings.OutputDirectory;

        // If the immediate folder (e.g. a gallery folder with exotic Unicode chars) might itself be rejected,
        // replace the gallery leaf folder with an ASCII-safe PostId folder.
        var safeId = SanitizeAsciiSegment(item.PostId, "post", 24);
        if (item.IsPartOfMultiItemGallery && settings.PutGalleriesInOwnFolder)
        {
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrWhiteSpace(parent))
                dir = Path.Combine(parent, safeId);
            var itemFile = BuildGalleryItemFileName(item.GalleryIndex, item.GalleryTotal, ext);
            return Path.Combine(dir, itemFile);
        }

        var suffix = item.GalleryTotal > 1 && item.GalleryIndex > 0
            ? $"_{item.GalleryIndex:D2}"
            : string.Empty;
        return Path.Combine(dir, $"{safeId}{suffix}{ext}");
    }

    public static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return ".jpg";

        var cleaned = extension.Trim();
        var qIdx = cleaned.IndexOfAny(['?', '#', '&', ':']);
        if (qIdx >= 0)
            cleaned = cleaned[..qIdx];

        cleaned = cleaned.TrimStart('.');
        var sb = new StringBuilder(8);
        foreach (var ch in cleaned)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(char.ToLowerInvariant(ch));
                if (sb.Length >= 8) break;
            }
        }

        if (sb.Length == 0)
            return ".jpg";

        var normalized = "." + sb;
        return normalized == ".jpeg" ? ".jpg" : normalized;
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.##} {units[unit]}";
    }

    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec < 1) return "0 B/s";
        return $"{FormatBytes((long)bytesPerSec)}/s";
    }

    /// <summary>
    /// Recursively removes empty subdirectories underneath <paramref name="rootDirectory"/>
    /// (bottom-up), never deleting <paramref name="rootDirectory"/> itself.
    /// </summary>
    public static int DeleteEmptySubfolders(string rootDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            return 0;

        var removed = 0;
        DeleteEmptySubfoldersRecursive(rootDirectory, isRoot: true, ref removed, ct);
        return removed;
    }

    private static void DeleteEmptySubfoldersRecursive(string dir, bool isRoot, ref int removed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string[] subDirs;
        try
        {
            subDirs = Directory.GetDirectories(dir);
        }
        catch
        {
            return;
        }

        foreach (var sub in subDirs)
            DeleteEmptySubfoldersRecursive(sub, isRoot: false, ref removed, ct);

        if (isRoot)
            return;

        try
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir, recursive: false);
                removed++;
            }
        }
        catch
        {
            // Ignore locked or inaccessible directories
        }
    }
}
