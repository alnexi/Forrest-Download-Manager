using System.Diagnostics;

namespace Forrest.Core.Engine;

/// <summary>
/// Thread-safe async token bucket rate limiter supporting live dynamic limit updates (0 = unlimited).
/// </summary>
public sealed class BandwidthLimiter : IDisposable
{
    private readonly SemaphoreSlim _queueGate = new(1, 1);
    private readonly Lock _stateLock = new();

    private long _bytesPerSec;
    private double _availableTokens;
    private long _lastTimestamp;
    private CancellationTokenSource _limitChangedCts = new();
    private bool _disposed;

    public BandwidthLimiter(long bytesPerSec = 0)
    {
        _bytesPerSec = Math.Max(0, bytesPerSec);
        _lastTimestamp = Stopwatch.GetTimestamp();
        _availableTokens = 0;
    }

    public long BytesPerSec => Volatile.Read(ref _bytesPerSec);

    /// <summary>
    /// Suggests a read buffer size that keeps pacing smooth across concurrent workers.
    /// </summary>
    public int SuggestedBufferSize
    {
        get
        {
            long rate = BytesPerSec;
            if (rate <= 0)
            {
                return 65536;
            }

            return Math.Clamp((int)(rate / 16), 2048, 65536);
        }
    }

    /// <summary>
    /// Updates the rate limit live while downloads are running (0 = unlimited).
    /// </summary>
    public void UpdateLimit(long bytesPerSec)
    {
        long normalized = Math.Max(0, bytesPerSec);
        CancellationTokenSource? oldCts;

        lock (_stateLock)
        {
            _bytesPerSec = normalized;
            _lastTimestamp = Stopwatch.GetTimestamp();
            double maxBurst = GetMaxBurst(normalized);
            _availableTokens = Math.Min(_availableTokens, maxBurst);

            oldCts = _limitChangedCts;
            _limitChangedCts = new CancellationTokenSource();
        }

        try
        {
            oldCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed
        }
        finally
        {
            oldCts.Dispose();
        }
    }

    /// <summary>
    /// Acquires permission to transfer up to <paramref name="requestedBytes"/> bytes.
    /// </summary>
    public async ValueTask<int> AcquireAsync(int requestedBytes, CancellationToken cancellationToken)
    {
        if (requestedBytes <= 0)
        {
            return 0;
        }

        if (BytesPerSec <= 0)
        {
            return requestedBytes;
        }

        await _queueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int delayMs;
                CancellationToken changeToken;

                lock (_stateLock)
                {
                    long rate = _bytesPerSec;
                    if (rate <= 0)
                    {
                        return requestedBytes;
                    }

                    long now = Stopwatch.GetTimestamp();
                    double elapsedSeconds = Math.Max(0, (now - _lastTimestamp) / (double)Stopwatch.Frequency);
                    _lastTimestamp = now;

                    double maxBurst = GetMaxBurst(rate);
                    _availableTokens = Math.Min(maxBurst, _availableTokens + elapsedSeconds * rate);

                    int chunkLimit = Math.Clamp((int)(rate / 16), 2048, 65536);
                    int desired = Math.Min(requestedBytes, chunkLimit);

                    if (_availableTokens >= 1.0)
                    {
                        int granted = (int)Math.Min(desired, Math.Max(1, Math.Floor(_availableTokens)));
                        _availableTokens -= granted;
                        return granted;
                    }

                    double targetTokens = Math.Min(desired, Math.Max(1024, chunkLimit / 4.0));
                    double deficit = Math.Max(1.0, targetTokens - _availableTokens);
                    delayMs = Math.Clamp((int)Math.Ceiling(deficit / rate * 1000.0), 2, 100);
                    changeToken = _limitChangedCts.Token;
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, changeToken);
                try
                {
                    await Task.Delay(delayMs, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Limit was updated live; re-evaluate immediately.
                }
            }
        }
        finally
        {
            _queueGate.Release();
        }
    }

    /// <summary>
    /// Returns unused tokens when a socket read or tighter limiter used fewer bytes than granted.
    /// </summary>
    public void Refund(int unusedBytes)
    {
        if (unusedBytes <= 0)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_bytesPerSec <= 0)
            {
                return;
            }

            double maxBurst = GetMaxBurst(_bytesPerSec);
            _availableTokens = Math.Min(maxBurst, _availableTokens + unusedBytes);
        }
    }

    private static double GetMaxBurst(long bytesPerSec) =>
        bytesPerSec <= 0 ? 0 : Math.Clamp(bytesPerSec * 0.08, 4096.0, 65536.0);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _limitChangedCts.Dispose();
        _queueGate.Dispose();
    }
}
