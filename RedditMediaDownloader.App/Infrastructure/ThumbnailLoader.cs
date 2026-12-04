using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RedditMediaDownloader.App.Infrastructure;

public sealed class ThumbnailLoader : IDisposable
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(4, 4);
    private readonly SemaphoreSlim _localGate = new(3, 3);
    private readonly ConcurrentDictionary<string, ImageSource?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ImageSource?> _localCache = new(StringComparer.OrdinalIgnoreCase);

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

        if (_localCache.TryGetValue(path, out var cached))
            return cached;

        await _localGate.WaitAsync(ct);
        try
        {
            if (_localCache.TryGetValue(path, out cached))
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

            if (_localCache.Count > 350)
                _localCache.Clear();

            _localCache[path] = bmp;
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

        if (_cache.TryGetValue(url, out var cached))
            return cached;

        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(url, out cached))
                return cached;

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var ua = string.IsNullOrWhiteSpace(userAgent)
                ? "windows:RedditMediaDownloader:v1.0.0 (by /u/dotnet_desktop_app)"
                : userAgent.Trim();
            req.Headers.TryAddWithoutValidation("User-Agent", ua);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _cache[url] = null;
                return null;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024)
            {
                _cache[url] = null;
                return null;
            }

            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 104;
                bmp.StreamSource = ms;
                bmp.EndInit();
            }
            bmp.Freeze();

            if (_cache.Count > 400)
                _cache.Clear();

            _cache[url] = bmp;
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
        _http.Dispose();
        _gate.Dispose();
        _localGate.Dispose();
    }
}
