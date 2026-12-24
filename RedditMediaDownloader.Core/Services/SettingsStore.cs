using System.Text.Json;
using System.Text.Json.Serialization;
using RedditMediaDownloader.Core.Models;

namespace RedditMediaDownloader.Core.Services;

/// <summary>
/// Thread-safe atomic file writer that uses a unique temp file per write and retries
/// transient Windows sharing violations (e.g., Windows Defender / Search Indexer scans).
/// </summary>
internal static class AtomicFileWriter
{
    public static void WriteAllTextAtomic(string targetPath, string content, Lock fileLock)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        lock (fileLock)
        {
            var tempPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, content);

                const int maxAttempts = 6;
                for (var attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    try
                    {
                        File.Move(tempPath, targetPath, overwrite: true);
                        return;
                    }
                    catch (IOException) when (attempt < maxAttempts)
                    {
                        Thread.Sleep(40 * attempt);
                    }
                    catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                    {
                        Thread.Sleep(40 * attempt);
                    }
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
        }
    }

    public static string? ReadAllTextShared(string path)
    {
        if (!File.Exists(path))
            return null;

        const int maxAttempts = 4;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd();
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(35 * attempt);
            }
        }

        return null;
    }

    public static void TryDeleteWithRetry(string path, Lock fileLock)
    {
        lock (fileLock)
        {
            for (var attempt = 1; attempt <= 4; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                    return;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(35 * attempt);
                }
                catch
                {
                    return;
                }
            }
        }
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Lock _ioLock = new();

    public string SettingsPath { get; }

    public SettingsStore(string? customDirectory = null)
    {
        var dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RedditMediaDownloader");
        SettingsPath = Path.Combine(dir, "settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            var json = AtomicFileWriter.ReadAllTextShared(SettingsPath);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (!string.IsNullOrWhiteSpace(loaded.EncryptedOAuthClientSecret) &&
                        string.IsNullOrWhiteSpace(loaded.OAuthClientSecret))
                    {
                        loaded.OAuthClientSecret = SecretProtector.Unprotect(loaded.EncryptedOAuthClientSecret);
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to default settings if corrupted
        }

        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        // Encrypt OAuth client secret via Windows DPAPI before persisting to disk
        var toPersist = settings.Clone();
        if (!string.IsNullOrWhiteSpace(toPersist.OAuthClientSecret))
        {
            toPersist.EncryptedOAuthClientSecret = SecretProtector.Protect(toPersist.OAuthClientSecret);
            toPersist.OAuthClientSecret = string.Empty;
        }
        else
        {
            toPersist.EncryptedOAuthClientSecret = string.Empty;
        }

        var json = JsonSerializer.Serialize(toPersist, JsonOptions);
        AtomicFileWriter.WriteAllTextAtomic(SettingsPath, json, _ioLock);
    }
}

public sealed class HistoryRecord
{
    public string UniqueKey { get; set; } = string.Empty;
    public string LocalPath { get; set; } = string.Empty;
    public string? Sha256 { get; set; }
    public ulong? PerceptualHash { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long FileSize { get; set; }
    public DateTimeOffset DownloadedUtc { get; set; } = DateTimeOffset.UtcNow;
    public string PostTitle { get; set; } = string.Empty;
    public string Subreddit { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string PostPermalink { get; set; } = string.Empty;
    public MediaKind Kind { get; set; } = MediaKind.Image;

    public long PixelArea => (long)Width * Height;
}

public sealed class DownloadHistoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Lock _sync = new();
    private readonly Lock _ioLock = new();
    private readonly Dictionary<string, HistoryRecord> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _hashToPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(ulong Hash, string Key)> _perceptualIndex = [];
    private bool _dirty;
    private long _lastSaveTicks;
    private long _version = 1;

    public string HistoryPath { get; }

    public long Version => Volatile.Read(ref _version);

    public DownloadHistoryStore(string? customDirectory = null)
    {
        var dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RedditMediaDownloader");
        HistoryPath = Path.Combine(dir, "history.json");
        Load();
    }

    public int Count
    {
        get { lock (_sync) return _entries.Count; }
    }

    public int UniqueHashCount
    {
        get { lock (_sync) return _hashToPath.Count; }
    }

    public int PerceptualHashCount
    {
        get { lock (_sync) return _perceptualIndex.Count; }
    }

    public long TotalBytesTracked
    {
        get { lock (_sync) return _entries.Values.Sum(v => v.FileSize); }
    }

    public bool Contains(string uniqueKey)
    {
        lock (_sync) return _entries.ContainsKey(uniqueKey);
    }

    public string? TryGetSavedPath(string uniqueKey)
    {
        lock (_sync) return _entries.TryGetValue(uniqueKey, out var rec) ? rec.LocalPath : null;
    }

    public bool TryFindExistingByHash(string? sha256, out string? existingPath)
    {
        existingPath = null;
        if (string.IsNullOrWhiteSpace(sha256))
            return false;

        string? candidate;
        lock (_sync)
        {
            if (!_hashToPath.TryGetValue(sha256, out candidate))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
        {
            existingPath = candidate;
            return true;
        }

        return false;
    }

    public bool TryFindVisualDuplicate(ulong dHash, int maxHammingDistance, out HistoryRecord? match, string? excludePostId = null)
    {
        match = null;
        HistoryRecord? bestCandidate = null;
        var bestDist = int.MaxValue;
        var excludePrefix = string.IsNullOrWhiteSpace(excludePostId) ? null : excludePostId.Trim() + "_";

        lock (_sync)
        {
            foreach (var (storedHash, key) in _perceptualIndex)
            {
                if (excludePrefix is not null && key.StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                var dist = PerceptualHashHelper.HammingDistance(dHash, storedHash);
                if (dist <= maxHammingDistance && dist < bestDist && _entries.TryGetValue(key, out var rec))
                {
                    bestDist = dist;
                    bestCandidate = rec;
                    if (dist == 0) break;
                }
            }
        }

        if (bestCandidate is not null && !string.IsNullOrWhiteSpace(bestCandidate.LocalPath) && File.Exists(bestCandidate.LocalPath))
        {
            match = bestCandidate;
            return true;
        }

        return false;
    }

    public void MarkDownloaded(
        string uniqueKey,
        string localPath,
        string? sha256 = null,
        long fileSize = 0,
        MediaItem? item = null,
        ulong? perceptualHash = null,
        int width = 0,
        int height = 0)
    {
        lock (_sync)
        {
            var record = new HistoryRecord
            {
                UniqueKey = uniqueKey,
                LocalPath = localPath,
                Sha256 = sha256,
                PerceptualHash = perceptualHash,
                Width = width > 0 ? width : item?.Width ?? 0,
                Height = height > 0 ? height : item?.Height ?? 0,
                FileSize = fileSize,
                DownloadedUtc = DateTimeOffset.UtcNow,
                PostTitle = item?.PostTitle ?? Path.GetFileNameWithoutExtension(localPath),
                Subreddit = item?.Subreddit ?? string.Empty,
                Author = item?.Author ?? string.Empty,
                PostPermalink = item?.PostPermalink ?? string.Empty,
                Kind = item?.Kind ?? MediaKind.Image
            };

            _entries[uniqueKey] = record;

            if (!string.IsNullOrWhiteSpace(sha256))
                _hashToPath[sha256] = localPath;

            if (perceptualHash is ulong ph)
            {
                _perceptualIndex.RemoveAll(e => e.Key.Equals(uniqueKey, StringComparison.OrdinalIgnoreCase));
                _perceptualIndex.Add((ph, uniqueKey));
            }

            _dirty = true;
            Interlocked.Increment(ref _version);
        }
    }

    public void ReplaceUpgradedRecord(string oldUniqueKey, string newUniqueKey, string newLocalPath, string? newSha256, long newSize, MediaItem? item, ulong perceptualHash, int newWidth, int newHeight)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(oldUniqueKey, out var oldRec))
            {
                oldRec.LocalPath = newLocalPath;
                oldRec.Sha256 = newSha256;
                oldRec.Width = newWidth;
                oldRec.Height = newHeight;
                oldRec.FileSize = newSize;
                oldRec.PerceptualHash = perceptualHash;
                _dirty = true;
                Interlocked.Increment(ref _version);
            }
        }

        MarkDownloaded(newUniqueKey, newLocalPath, newSha256, newSize, item, perceptualHash, newWidth, newHeight);
    }

    public List<HistoryRecord> GetLibraryRecords()
    {
        lock (_sync)
        {
            var uniqueByPath = new Dictionary<string, HistoryRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var rec in _entries.Values.OrderByDescending(r => r.DownloadedUtc))
            {
                if (string.IsNullOrWhiteSpace(rec.LocalPath))
                    continue;
                uniqueByPath.TryAdd(rec.LocalPath, rec);
            }
            return uniqueByPath.Values.ToList();
        }
    }

    public void RemoveRecordByPath(string localPath)
    {
        var changed = false;
        lock (_sync)
        {
            var keys = _entries
                .Where(kv => string.Equals(kv.Value.LocalPath, localPath, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var k in keys)
            {
                _entries.Remove(k);
                changed = true;
            }
            if (changed)
            {
                RebuildIndexesLocked();
                _dirty = true;
                Interlocked.Increment(ref _version);
            }
        }

        if (changed) Save();
    }

    public int PruneMissingFiles()
    {
        var removed = 0;
        // Take a path snapshot under lock, then run File.Exists OUTSIDE the lock so concurrent reads/downloads never stall!
        List<(string Key, string Path)> candidates;
        lock (_sync)
        {
            candidates = _entries
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Value.LocalPath))
                .Select(kv => (kv.Key, kv.Value.LocalPath))
                .ToList();
        }

        var deadKeys = new List<string>();
        foreach (var (key, path) in candidates)
        {
            if (!File.Exists(path))
                deadKeys.Add(key);
        }

        if (deadKeys.Count > 0)
        {
            lock (_sync)
            {
                foreach (var key in deadKeys)
                {
                    if (_entries.Remove(key))
                        removed++;
                }

                if (removed > 0)
                {
                    RebuildIndexesLocked();
                    _dirty = true;
                    Interlocked.Increment(ref _version);
                }
            }
        }

        if (removed > 0)
            Save();

        return removed;
    }

    /// <summary>
    /// Saves only if changes occurred and at least <paramref name="minInterval"/> has elapsed
    /// since the previous write, avoiding redundant multi-megabyte disk writes during fast sweeps.
    /// </summary>
    public void SaveIfDirty(TimeSpan minInterval)
    {
        lock (_sync)
        {
            if (!_dirty)
                return;

            var elapsedMs = Environment.TickCount64 - _lastSaveTicks;
            if (_lastSaveTicks > 0 && elapsedMs < minInterval.TotalMilliseconds)
                return;
        }

        Save();
    }

    public void Save()
    {
        lock (_ioLock)
        {
            Dictionary<string, HistoryRecord> snapshot;
            lock (_sync)
            {
                snapshot = new Dictionary<string, HistoryRecord>(_entries, StringComparer.OrdinalIgnoreCase);
                _dirty = false;
                _lastSaveTicks = Environment.TickCount64;
            }

            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            AtomicFileWriter.WriteAllTextAtomic(HistoryPath, json, _ioLock);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _hashToPath.Clear();
            _perceptualIndex.Clear();
            _dirty = false;
            Interlocked.Increment(ref _version);
        }

        AtomicFileWriter.TryDeleteWithRetry(HistoryPath, _ioLock);
    }

    private void RebuildIndexesLocked()
    {
        _hashToPath.Clear();
        _perceptualIndex.Clear();
        foreach (var (key, rec) in _entries)
        {
            if (!string.IsNullOrWhiteSpace(rec.Sha256) && !string.IsNullOrWhiteSpace(rec.LocalPath))
                _hashToPath[rec.Sha256] = rec.LocalPath;
            if (rec.PerceptualHash is ulong ph)
                _perceptualIndex.Add((ph, key));
        }
    }

    private void Load()
    {
        try
        {
            var json = AtomicFileWriter.ReadAllTextShared(HistoryPath);
            if (string.IsNullOrWhiteSpace(json))
                return;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            lock (_sync)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var path = prop.Value.GetString() ?? string.Empty;
                        _entries[prop.Name] = new HistoryRecord
                        {
                            UniqueKey = prop.Name,
                            LocalPath = path,
                            PostTitle = Path.GetFileNameWithoutExtension(path)
                        };
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        var rec = prop.Value.Deserialize<HistoryRecord>(JsonOptions);
                        if (rec is not null)
                        {
                            if (string.IsNullOrWhiteSpace(rec.UniqueKey))
                                rec.UniqueKey = prop.Name;
                            _entries[prop.Name] = rec;
                        }
                    }
                }
                RebuildIndexesLocked();
                _dirty = false;
            }
        }
        catch { }
    }
}

public sealed class WatchlistStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Lock _sync = new();
    private readonly Lock _ioLock = new();
    private List<WatchlistEntry>? _cache;

    public string WatchlistPath { get; }

    public WatchlistStore(string? customDirectory = null)
    {
        var dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RedditMediaDownloader");
        WatchlistPath = Path.Combine(dir, "watchlist.json");
    }

    public List<WatchlistEntry> Load()
    {
        lock (_sync)
        {
            if (_cache is not null)
                return CloneEntries(_cache);
        }

        List<WatchlistEntry> loaded = [];
        try
        {
            var json = AtomicFileWriter.ReadAllTextShared(WatchlistPath);
            if (!string.IsNullOrWhiteSpace(json))
                loaded = JsonSerializer.Deserialize<List<WatchlistEntry>>(json, JsonOptions) ?? [];
        }
        catch { }

        lock (_sync)
        {
            _cache ??= loaded;
            return CloneEntries(_cache);
        }
    }

    public void Save(IEnumerable<WatchlistEntry> entries)
    {
        var snapshot = CloneEntries(entries);
        lock (_sync)
            _cache = snapshot;

        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        AtomicFileWriter.WriteAllTextAtomic(WatchlistPath, json, _ioLock);
    }

    public Task SaveAsync(IEnumerable<WatchlistEntry> entries)
    {
        var snapshot = CloneEntries(entries);
        lock (_sync)
            _cache = snapshot;

        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        return Task.Run(() =>
        {
            try { AtomicFileWriter.WriteAllTextAtomic(WatchlistPath, json, _ioLock); } catch { }
        });
    }

    private static List<WatchlistEntry> CloneEntries(IEnumerable<WatchlistEntry> entries) =>
        entries.Select(e => new WatchlistEntry
        {
            Id = e.Id,
            SourceMode = e.SourceMode,
            Target = e.Target,
            Sort = e.Sort,
            Timeframe = e.Timeframe,
            Limit = e.Limit,
            IsUnlimited = e.IsUnlimited,
            DeepSweep = e.DeepSweep,
            Enabled = e.Enabled,
            LastSyncedUtc = e.LastSyncedUtc,
            LastMediaFound = e.LastMediaFound
        }).ToList();
}

public sealed class QueuePersistenceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Lock _ioLock = new();

    public string PendingQueuePath { get; }

    public QueuePersistenceStore(string? customDirectory = null)
    {
        var dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RedditMediaDownloader");
        PendingQueuePath = Path.Combine(dir, "pending_queue.json");
    }

    public List<MediaItem> LoadPending()
    {
        try
        {
            var json = AtomicFileWriter.ReadAllTextShared(PendingQueuePath);
            if (!string.IsNullOrWhiteSpace(json))
                return JsonSerializer.Deserialize<List<MediaItem>>(json, JsonOptions) ?? [];
        }
        catch { }

        return [];
    }

    public void SavePending(IEnumerable<MediaItem> pendingItems)
    {
        var list = pendingItems.ToList();
        if (list.Count == 0)
        {
            Clear();
            return;
        }

        var json = JsonSerializer.Serialize(list, JsonOptions);
        AtomicFileWriter.WriteAllTextAtomic(PendingQueuePath, json, _ioLock);
    }

    public void Clear()
    {
        AtomicFileWriter.TryDeleteWithRetry(PendingQueuePath, _ioLock);
    }
}
