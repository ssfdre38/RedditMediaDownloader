using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RedditMediaDownloader.App.Infrastructure;

internal sealed class LruImageCache(int capacity)
{
    private readonly Lock _sync = new();
    private readonly int _capacity = Math.Max(32, capacity);
    private readonly Dictionary<string, LinkedListNode<(string Key, ImageSource? Value)>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, ImageSource? Value)> _order = new();

    public bool TryGet(string key, out ImageSource? value)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    public void Put(string key, ImageSource? value)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _order.Remove(existing);
                existing.Value = (key, value);
                _order.AddFirst(existing);
                return;
            }

            if (_map.Count >= _capacity && _order.Last is { } oldest)
            {
                _order.RemoveLast();
                _map.Remove(oldest.Value.Key);
            }

            var node = new LinkedListNode<(string, ImageSource?)>((key, value));
            _order.AddFirst(node);
            _map[key] = node;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _order.Clear();
        }
    }
}

public sealed class ThumbnailLoader : IDisposable
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(4, 4);
    private readonly SemaphoreSlim _localGate = new(3, 3);
    private readonly LruImageCache _cache = new(400);
    private readonly LruImageCache _localCache = new(400);

    public ThumbnailLoader()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
    }

    public async Task<ImageSource?> LoadLocalAsync(string? path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        if (_localCache.TryGet(path, out var cached))
            return cached;

        await _localGate.WaitAsync(ct);
        try
        {
            if (_localCache.TryGet(path, out cached))
                return cached;

            var bmp = await Task.Run<ImageSource?>(() =>
            {
                try
                {
                    if (!File.Exists(path))
                        return null;

                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.SequentialScan);
                    var img = new BitmapImage();
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.DecodePixelWidth = 180;
                    img.StreamSource = fs;
                    img.EndInit();
                    img.Freeze();
                    return img;
                }
                catch
                {
                    return null;
                }
            }, ct);

            _localCache.Put(path, bmp);
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            _localGate.Release();
        }
    }

    public async Task<ImageSource?> LoadAsync(string? url, string userAgent, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        if (_cache.TryGet(url, out var cached))
            return cached;

        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGet(url, out cached))
                return cached;

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var ua = string.IsNullOrWhiteSpace(userAgent)
                ? "windows:RedditMediaDownloader:v3.3.0 (by /u/dotnet_desktop_app)"
                : userAgent.Trim();
            req.Headers.TryAddWithoutValidation("User-Agent", ua);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _cache.Put(url, null);
                return null;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024)
            {
                _cache.Put(url, null);
                return null;
            }

            var bmp = await Task.Run<ImageSource?>(() =>
            {
                try
                {
                    var img = new BitmapImage();
                    using var ms = new MemoryStream(bytes);
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.DecodePixelWidth = 104;
                    img.StreamSource = ms;
                    img.EndInit();
                    img.Freeze();
                    return img;
                }
                catch
                {
                    return null;
                }
            }, ct);

            _cache.Put(url, bmp);
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _cache.Clear();
        _localCache.Clear();
        _http.Dispose();
        _gate.Dispose();
        _localGate.Dispose();
    }
}
