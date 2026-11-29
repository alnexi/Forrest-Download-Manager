using System.Diagnostics;

namespace Forrest.Core.Engine;

/// <summary>
/// Computes smoothed transfer speed (bytes/sec) over a rolling 3-second window.
/// </summary>
internal sealed class SpeedCalculator
{
    private readonly Lock _lock = new();
    private readonly Queue<(long Timestamp, long Bytes)> _samples = new();
    private readonly long _windowTicks = Stopwatch.Frequency * 3;
    private long _startTimestamp = Stopwatch.GetTimestamp();
    private long _windowBytes;

    public void Reset()
    {
        lock (_lock)
        {
            _samples.Clear();
            _windowBytes = 0;
            _startTimestamp = Stopwatch.GetTimestamp();
        }
    }

    public void RecordBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            _samples.Enqueue((now, bytes));
            _windowBytes += bytes;
            PruneLocked(now);
        }
    }

    public double GetBytesPerSecond()
    {
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            PruneLocked(now);
            if (_windowBytes <= 0)
            {
                return 0;
            }

            double elapsedSeconds = Math.Clamp(
                (now - _startTimestamp) / (double)Stopwatch.Frequency,
                0.25,
                3.0);

            return _windowBytes / elapsedSeconds;
        }
    }

    private void PruneLocked(long now)
    {
        long cutoff = now - _windowTicks;
        while (_samples.Count > 0 && _samples.Peek().Timestamp < cutoff)
        {
            (_, long oldBytes) = _samples.Dequeue();
            _windowBytes -= oldBytes;
        }
    }
}
