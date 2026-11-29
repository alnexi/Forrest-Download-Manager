namespace Forrest.Tests.Infrastructure;

/// <summary>
/// Deterministic TimeProvider for scheduler tests without real-time waiting.
/// </summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset startUtc)
    {
        _utcNow = startUtc.ToUniversalTime();
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _utcNow;
        }
    }

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state, dueTime, period);
        lock (_lock)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        List<(TimerCallback Callback, object? State)> toFire = [];

        lock (_lock)
        {
            _utcNow = _utcNow.Add(delta);
            foreach (FakeTimer timer in _timers)
            {
                if (timer.ShouldFire(_utcNow))
                {
                    toFire.Add((timer.Callback, timer.State));
                }
            }
        }

        foreach ((TimerCallback cb, object? st) in toFire)
        {
            cb(st);
        }
    }

    internal void RemoveTimer(FakeTimer timer)
    {
        lock (_lock)
        {
            _timers.Remove(timer);
        }
    }

    internal sealed class FakeTimer : ITimer
    {
        private readonly FakeTimeProvider _owner;
        private DateTimeOffset _nextDueUtc;
        private TimeSpan _period;
        private bool _disposed;

        public FakeTimer(
            FakeTimeProvider owner,
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            _owner = owner;
            Callback = callback;
            State = state;
            _period = period;
            _nextDueUtc = dueTime == Timeout.InfiniteTimeSpan
                ? DateTimeOffset.MaxValue
                : owner.GetUtcNow().Add(dueTime);
        }

        public TimerCallback Callback { get; }
        public object? State { get; }

        public bool ShouldFire(DateTimeOffset nowUtc)
        {
            if (_disposed || nowUtc < _nextDueUtc)
            {
                return false;
            }

            _nextDueUtc = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                ? DateTimeOffset.MaxValue
                : nowUtc.Add(_period);
            return true;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (_disposed)
            {
                return false;
            }

            _period = period;
            _nextDueUtc = dueTime == Timeout.InfiniteTimeSpan
                ? DateTimeOffset.MaxValue
                : _owner.GetUtcNow().Add(dueTime);
            return true;
        }

        public void Dispose()
        {
            _disposed = true;
            _owner.RemoveTimer(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
