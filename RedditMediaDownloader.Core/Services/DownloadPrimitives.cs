using System.Diagnostics;

namespace RedditMediaDownloader.Core.Services;

public sealed class PauseTokenSource
{
    private volatile TaskCompletionSource? _pausedTcs;

    public bool IsPaused => _pausedTcs is not null;

    public PauseToken Token => new(this);

    public void Pause()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.CompareExchange(ref _pausedTcs, tcs, null);
    }

    public void Resume()
    {
        var tcs = Interlocked.Exchange(ref _pausedTcs, null);
        tcs?.TrySetResult();
    }

    internal Task WaitWhilePausedAsync(CancellationToken ct)
    {
        var tcs = _pausedTcs;
        if (tcs is null)
            return Task.CompletedTask;

        return tcs.Task.WaitAsync(ct);
    }
}

public readonly struct PauseToken(PauseTokenSource? source)
{
    public static PauseToken None => default;

    public bool IsPaused => source?.IsPaused ?? false;

    public Task WaitWhilePausedAsync(CancellationToken ct = default) =>
        source is null ? Task.CompletedTask : source.WaitWhilePausedAsync(ct);
}

public sealed class BandwidthThrottler
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _availableBytes;
    private long _lastTicks;
    private long _maxBytesPerSec;

    public BandwidthThrottler(int maxKilobytesPerSec = 0)
    {
        SetLimitKBps(maxKilobytesPerSec);
        _lastTicks = _clock.ElapsedTicks;
    }

    public void SetLimitKBps(int maxKilobytesPerSec)
    {
        var bytesPerSec = maxKilobytesPerSec > 0 ? maxKilobytesPerSec * 1024L : 0L;
        Interlocked.Exchange(ref _maxBytesPerSec, bytesPerSec);
    }

    public async Task ThrottleAsync(int byteCount, CancellationToken ct)
    {
        var limit = Interlocked.Read(ref _maxBytesPerSec);
        if (limit <= 0 || byteCount <= 0)
            return;

        await _lock.WaitAsync(ct);
        try
        {
            while (true)
            {
                limit = Interlocked.Read(ref _maxBytesPerSec);
                if (limit <= 0)
                    return;

                var now = _clock.ElapsedTicks;
                var elapsedSec = (now - _lastTicks) / (double)Stopwatch.Frequency;
                _lastTicks = now;

                _availableBytes = Math.Min(limit, _availableBytes + elapsedSec * limit);

                if (_availableBytes >= byteCount)
                {
                    _availableBytes -= byteCount;
                    return;
                }

                var deficit = byteCount - _availableBytes;
                var waitMs = Math.Clamp((int)Math.Ceiling(deficit * 1000.0 / limit), 10, 500);
                await Task.Delay(waitMs, ct);
            }
        }
        finally
        {
            _lock.Release();
        }
    }
}

public sealed class TransferSpeedTracker
{
    private readonly Lock _sync = new();
    private readonly Queue<(long TimestampMs, long Bytes)> _window = new();
    private long _windowBytes;
    private long _totalBytes;
    private const long WindowMs = 3000;

    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    public void Record(long bytes)
    {
        if (bytes <= 0) return;

        Interlocked.Add(ref _totalBytes, bytes);
        var now = Environment.TickCount64;

        lock (_sync)
        {
            _window.Enqueue((now, bytes));
            _windowBytes += bytes;
            PruneLocked(now);
        }
    }

    public double GetBytesPerSecond()
    {
        var now = Environment.TickCount64;
        lock (_sync)
        {
            PruneLocked(now);
            if (_window.Count == 0)
                return 0;

            var spanMs = Math.Max(350, now - _window.Peek().TimestampMs);
            return _windowBytes * 1000.0 / spanMs;
        }
    }

    private void PruneLocked(long now)
    {
        while (_window.Count > 0 && now - _window.Peek().TimestampMs > WindowMs)
        {
            var old = _window.Dequeue();
            _windowBytes -= old.Bytes;
        }
    }
}
