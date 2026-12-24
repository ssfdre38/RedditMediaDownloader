using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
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

public sealed class DownloadHistoryStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private const int DHashBandCount = 5;

    private readonly Lock _sync = new();
    private readonly Lock _ioLock = new();
    private readonly Dictionary<string, HistoryRecord> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _hashToPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ulong> _keyToDHash = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ushort, HashSet<string>>[] _dHashBands = CreateBandTables();

    private readonly HashSet<string> _pendingUpserts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingDeletes = new(StringComparer.OrdinalIgnoreCase);
    private bool _pendingClear;
    private bool _dirty;
    private long _lastSaveTicks;
    private long _version = 1;

    public string HistoryPath { get; }
    public string LegacyJsonPath { get; }

    public long Version => Volatile.Read(ref _version);

    public DownloadHistoryStore(string? customDirectory = null)
    {
        var dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RedditMediaDownloader");
        Directory.CreateDirectory(dir);
        HistoryPath = Path.Combine(dir, "history.db");
        LegacyJsonPath = Path.Combine(dir, "history.json");
        InitializeDatabase();
        Load();
    }

    private static Dictionary<ushort, HashSet<string>>[] CreateBandTables()
    {
        var tables = new Dictionary<ushort, HashSet<string>>[DHashBandCount];
        for (var i = 0; i < DHashBandCount; i++)
            tables[i] = [];
        return tables;
    }

    private static void ExtractDHashBands(ulong h, Span<ushort> bands)
    {
        bands[0] = (ushort)(h & 0x1FFFUL);
        bands[1] = (ushort)((h >> 13) & 0x1FFFUL);
        bands[2] = (ushort)((h >> 26) & 0x1FFFUL);
        bands[3] = (ushort)((h >> 39) & 0x1FFFUL);
        bands[4] = (ushort)((h >> 52) & 0x0FFFUL);
    }

    private SqliteConnection OpenConnection()
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = HistoryPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeDatabase()
    {
        lock (_ioLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS history (
                    unique_key TEXT PRIMARY KEY COLLATE NOCASE,
                    local_path TEXT NOT NULL DEFAULT '',
                    sha256 TEXT,
                    perceptual_hash INTEGER,
                    width INTEGER NOT NULL DEFAULT 0,
                    height INTEGER NOT NULL DEFAULT 0,
                    file_size INTEGER NOT NULL DEFAULT 0,
                    downloaded_utc TEXT NOT NULL DEFAULT '',
                    post_title TEXT NOT NULL DEFAULT '',
                    subreddit TEXT NOT NULL DEFAULT '',
                    author TEXT NOT NULL DEFAULT '',
                    post_permalink TEXT NOT NULL DEFAULT '',
                    kind TEXT NOT NULL DEFAULT 'Image'
                );
                """;
            cmd.ExecuteNonQuery();
        }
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
        get { lock (_sync) return _keyToDHash.Count; }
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
            if (maxHammingDistance <= 4)
            {
                // 5-band pigeonhole lookup: for Hamming distance <= 4 across 5 disjoint bit bands,
                // at least one band MUST match identically — O(1) instead of scanning 50,000+ entries!
                Span<ushort> bands = stackalloc ushort[DHashBandCount];
                ExtractDHashBands(dHash, bands);
                HashSet<string>? visited = null;

                for (var b = 0; b < DHashBandCount; b++)
                {
                    if (!_dHashBands[b].TryGetValue(bands[b], out var bucket))
                        continue;

                    foreach (var key in bucket)
                    {
                        if (excludePrefix is not null && key.StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
                            continue;

                        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (!visited.Add(key))
                            continue;

                        if (!_keyToDHash.TryGetValue(key, out var storedHash))
                            continue;

                        var dist = PerceptualHashHelper.HammingDistance(dHash, storedHash);
                        if (dist <= maxHammingDistance && dist < bestDist && _entries.TryGetValue(key, out var rec))
                        {
                            bestDist = dist;
                            bestCandidate = rec;
                            if (dist == 0)
                                goto DoneSearch;
                        }
                    }
                }
            }
            else
            {
                foreach (var (key, storedHash) in _keyToDHash)
                {
                    if (excludePrefix is not null && key.StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var dist = PerceptualHashHelper.HammingDistance(dHash, storedHash);
                    if (dist <= maxHammingDistance && dist < bestDist && _entries.TryGetValue(key, out var rec))
                    {
                        bestDist = dist;
                        bestCandidate = rec;
                        if (dist == 0)
                            break;
                    }
                }
            }

        DoneSearch:;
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

            UpdateDHashIndexLocked(uniqueKey, perceptualHash);

            _pendingDeletes.Remove(uniqueKey);
            _pendingUpserts.Add(uniqueKey);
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
                if (!string.IsNullOrWhiteSpace(newSha256))
                    _hashToPath[newSha256] = newLocalPath;
                UpdateDHashIndexLocked(oldUniqueKey, perceptualHash);
                _pendingDeletes.Remove(oldUniqueKey);
                _pendingUpserts.Add(oldUniqueKey);
                _dirty = true;
                Interlocked.Increment(ref _version);
            }
        }

        MarkDownloaded(newUniqueKey, newLocalPath, newSha256, newSize, item, perceptualHash, newWidth, newHeight);
    }

    public HistoryRecord? TryGetRecordByKey(string uniqueKey)
    {
        if (string.IsNullOrWhiteSpace(uniqueKey))
            return null;
        lock (_sync)
            return _entries.TryGetValue(uniqueKey, out var rec) ? CloneRecord(rec) : null;
    }

    public HistoryRecord? TryGetRecordByPath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
            return null;
        lock (_sync)
        {
            foreach (var rec in _entries.Values)
            {
                if (string.Equals(rec.LocalPath, localPath, StringComparison.OrdinalIgnoreCase))
                    return CloneRecord(rec);
            }
        }
        return null;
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
                _pendingUpserts.Remove(k);
                _pendingDeletes.Add(k);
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
                    {
                        _pendingUpserts.Remove(key);
                        _pendingDeletes.Add(key);
                        removed++;
                    }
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
    /// Saves only dirty delta rows (O(delta) SQLite transaction) if at least <paramref name="minInterval"/>
    /// has elapsed since the previous flush.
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
            bool doClear;
            List<string> deletes;
            List<HistoryRecord> upserts;

            lock (_sync)
            {
                if (!_dirty && !_pendingClear && _pendingUpserts.Count == 0 && _pendingDeletes.Count == 0)
                    return;

                doClear = _pendingClear;
                deletes = _pendingDeletes.ToList();
                upserts = new List<HistoryRecord>(_pendingUpserts.Count);
                foreach (var key in _pendingUpserts)
                {
                    if (_entries.TryGetValue(key, out var rec))
                        upserts.Add(CloneRecord(rec));
                }

                _pendingClear = false;
                _pendingDeletes.Clear();
                _pendingUpserts.Clear();
                _dirty = false;
                _lastSaveTicks = Environment.TickCount64;
            }

            CommitDeltaToSqlite(doClear, deletes, upserts);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _hashToPath.Clear();
            _keyToDHash.Clear();
            for (var i = 0; i < DHashBandCount; i++)
                _dHashBands[i].Clear();
            _pendingUpserts.Clear();
            _pendingDeletes.Clear();
            _pendingClear = true;
            _dirty = true;
            Interlocked.Increment(ref _version);
        }

        Save();
    }

    public void Dispose()
    {
        try { Save(); } catch { }
    }

    private void CommitDeltaToSqlite(bool doClear, List<string> deletes, List<HistoryRecord> upserts)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        if (doClear)
        {
            using var clearCmd = conn.CreateCommand();
            clearCmd.Transaction = tx;
            clearCmd.CommandText = "DELETE FROM history;";
            clearCmd.ExecuteNonQuery();
        }

        if (deletes.Count > 0 && !doClear)
        {
            using var delCmd = conn.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM history WHERE unique_key = $k;";
            var pKey = delCmd.Parameters.Add("$k", SqliteType.Text);
            foreach (var key in deletes)
            {
                pKey.Value = key;
                delCmd.ExecuteNonQuery();
            }
        }

        if (upserts.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO history
                    (unique_key, local_path, sha256, perceptual_hash, width, height, file_size,
                     downloaded_utc, post_title, subreddit, author, post_permalink, kind)
                VALUES
                    ($k, $lp, $sha, $ph, $w, $h, $sz, $dt, $title, $sub, $auth, $link, $kind);
                """;

            var pKey = cmd.Parameters.Add("$k", SqliteType.Text);
            var pLp = cmd.Parameters.Add("$lp", SqliteType.Text);
            var pSha = cmd.Parameters.Add("$sha", SqliteType.Text);
            var pPh = cmd.Parameters.Add("$ph", SqliteType.Integer);
            var pW = cmd.Parameters.Add("$w", SqliteType.Integer);
            var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
            var pSz = cmd.Parameters.Add("$sz", SqliteType.Integer);
            var pDt = cmd.Parameters.Add("$dt", SqliteType.Text);
            var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
            var pSub = cmd.Parameters.Add("$sub", SqliteType.Text);
            var pAuth = cmd.Parameters.Add("$auth", SqliteType.Text);
            var pLink = cmd.Parameters.Add("$link", SqliteType.Text);
            var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);

            foreach (var rec in upserts)
            {
                pKey.Value = rec.UniqueKey;
                pLp.Value = rec.LocalPath ?? string.Empty;
                pSha.Value = string.IsNullOrWhiteSpace(rec.Sha256) ? DBNull.Value : rec.Sha256;
                pPh.Value = rec.PerceptualHash is ulong ph ? unchecked((long)ph) : DBNull.Value;
                pW.Value = rec.Width;
                pH.Value = rec.Height;
                pSz.Value = rec.FileSize;
                pDt.Value = rec.DownloadedUtc.ToString("O");
                pTitle.Value = rec.PostTitle ?? string.Empty;
                pSub.Value = rec.Subreddit ?? string.Empty;
                pAuth.Value = rec.Author ?? string.Empty;
                pLink.Value = rec.PostPermalink ?? string.Empty;
                pKind.Value = rec.Kind.ToString();
                cmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    private void UpdateDHashIndexLocked(string key, ulong? newHash)
    {
        Span<ushort> bands = stackalloc ushort[DHashBandCount];

        if (_keyToDHash.TryGetValue(key, out var oldHash))
        {
            if (newHash == oldHash)
                return;

            ExtractDHashBands(oldHash, bands);
            for (var b = 0; b < DHashBandCount; b++)
            {
                if (_dHashBands[b].TryGetValue(bands[b], out var bucket))
                {
                    bucket.Remove(key);
                    if (bucket.Count == 0)
                        _dHashBands[b].Remove(bands[b]);
                }
            }
            _keyToDHash.Remove(key);
        }

        if (newHash is ulong ph)
        {
            _keyToDHash[key] = ph;
            ExtractDHashBands(ph, bands);
            for (var b = 0; b < DHashBandCount; b++)
            {
                if (!_dHashBands[b].TryGetValue(bands[b], out var bucket))
                {
                    bucket = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _dHashBands[b][bands[b]] = bucket;
                }
                bucket.Add(key);
            }
        }
    }

    private void RebuildIndexesLocked()
    {
        _hashToPath.Clear();
        _keyToDHash.Clear();
        for (var i = 0; i < DHashBandCount; i++)
            _dHashBands[i].Clear();

        Span<ushort> bands = stackalloc ushort[DHashBandCount];
        foreach (var (key, rec) in _entries)
        {
            if (!string.IsNullOrWhiteSpace(rec.Sha256) && !string.IsNullOrWhiteSpace(rec.LocalPath))
                _hashToPath[rec.Sha256] = rec.LocalPath;

            if (rec.PerceptualHash is ulong ph)
            {
                _keyToDHash[key] = ph;
                ExtractDHashBands(ph, bands);
                for (var b = 0; b < DHashBandCount; b++)
                {
                    if (!_dHashBands[b].TryGetValue(bands[b], out var bucket))
                    {
                        bucket = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        _dHashBands[b][bands[b]] = bucket;
                    }
                    bucket.Add(key);
                }
            }
        }
    }

    private void Load()
    {
        var loadedFromDb = 0;
        try
        {
            lock (_ioLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT unique_key, local_path, sha256, perceptual_hash, width, height, file_size,
                           downloaded_utc, post_title, subreddit, author, post_permalink, kind
                    FROM history;
                    """;

                using var reader = cmd.ExecuteReader();
                lock (_sync)
                {
                    while (reader.Read())
                    {
                        var key = reader.GetString(0);
                        var rec = new HistoryRecord
                        {
                            UniqueKey = key,
                            LocalPath = reader.GetString(1),
                            Sha256 = reader.IsDBNull(2) ? null : reader.GetString(2),
                            PerceptualHash = reader.IsDBNull(3) ? null : unchecked((ulong)reader.GetInt64(3)),
                            Width = reader.GetInt32(4),
                            Height = reader.GetInt32(5),
                            FileSize = reader.GetInt64(6),
                            DownloadedUtc = DateTimeOffset.TryParse(reader.GetString(7), out var dt) ? dt : DateTimeOffset.UtcNow,
                            PostTitle = reader.GetString(8),
                            Subreddit = reader.GetString(9),
                            Author = reader.GetString(10),
                            PostPermalink = reader.GetString(11),
                            Kind = Enum.TryParse<MediaKind>(reader.GetString(12), ignoreCase: true, out var k) ? k : MediaKind.Image
                        };
                        _entries[key] = rec;
                        loadedFromDb++;
                    }
                    if (loadedFromDb > 0)
                        RebuildIndexesLocked();
                }
            }
        }
        catch { }

        // Seamless one-time migration from legacy history.json -> history.db (SQLite WAL)
        if (loadedFromDb == 0 && File.Exists(LegacyJsonPath))
            MigrateLegacyJson();
    }

    private void MigrateLegacyJson()
    {
        try
        {
            var json = AtomicFileWriter.ReadAllTextShared(LegacyJsonPath);
            if (string.IsNullOrWhiteSpace(json))
                return;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            var imported = new List<HistoryRecord>();
            lock (_sync)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var path = prop.Value.GetString() ?? string.Empty;
                        var rec = new HistoryRecord
                        {
                            UniqueKey = prop.Name,
                            LocalPath = path,
                            PostTitle = Path.GetFileNameWithoutExtension(path)
                        };
                        _entries[prop.Name] = rec;
                        imported.Add(rec);
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        var rec = prop.Value.Deserialize<HistoryRecord>(JsonOptions);
                        if (rec is not null)
                        {
                            if (string.IsNullOrWhiteSpace(rec.UniqueKey))
                                rec.UniqueKey = prop.Name;
                            _entries[prop.Name] = rec;
                            imported.Add(rec);
                        }
                    }
                }
                RebuildIndexesLocked();
                _dirty = false;
            }

            if (imported.Count > 0)
            {
                lock (_ioLock)
                    CommitDeltaToSqlite(doClear: false, deletes: [], upserts: imported);

                // Keep legacy JSON safely backed up instead of deleting it outright
                try
                {
                    var backupPath = LegacyJsonPath + ".migrated.bak";
                    File.Move(LegacyJsonPath, backupPath, overwrite: true);
                }
                catch { }
            }
        }
        catch { }
    }

    private static HistoryRecord CloneRecord(HistoryRecord rec) => new()
    {
        UniqueKey = rec.UniqueKey,
        LocalPath = rec.LocalPath,
        Sha256 = rec.Sha256,
        PerceptualHash = rec.PerceptualHash,
        Width = rec.Width,
        Height = rec.Height,
        FileSize = rec.FileSize,
        DownloadedUtc = rec.DownloadedUtc,
        PostTitle = rec.PostTitle,
        Subreddit = rec.Subreddit,
        Author = rec.Author,
        PostPermalink = rec.PostPermalink,
        Kind = rec.Kind
    };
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
