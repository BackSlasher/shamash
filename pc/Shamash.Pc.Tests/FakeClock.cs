namespace Shamash.Pc.Tests;

/// <summary>A TimeProvider whose time only moves when a test calls <see cref="Advance"/>; timers fire in order as it passes them.</summary>
internal sealed class FakeClock : TimeProvider
{
    private readonly object _lock = new();
    private long _now; // ms
    private readonly List<FakeTimer> _timers = [];

    public long NowMs { get { lock (_lock) return _now; } }

    public override long GetTimestamp() => NowMs;
    public override long TimestampFrequency => 1000;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(NowMs);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var t = new FakeTimer(this, callback, state);
        t.Change(dueTime, period);
        return t;
    }

    /// <summary>Moves time forward at once without firing timers (for code that only reads the clock).</summary>
    public void Jump(TimeSpan by) { lock (_lock) _now += (long)by.TotalMilliseconds; }

    /// <summary>Moves time forward in 100 ms steps, firing due timers and giving their continuations a moment to run.</summary>
    public async Task AdvanceAsync(TimeSpan by)
    {
        var end = NowMs + (long)by.TotalMilliseconds;
        while (NowMs < end)
        {
            List<FakeTimer> due;
            lock (_lock)
            {
                _now = Math.Min(end, _now + 100);
                due = _timers.Where(t => t.Due is { } d && d <= _now).ToList();
            }
            foreach (var t in due) t.Fire(this);
            await Task.Delay(2);
        }
        await Task.Delay(20);
    }

    private void Add(FakeTimer t) { lock (_lock) if (!_timers.Contains(t)) _timers.Add(t); }
    private void Remove(FakeTimer t) { lock (_lock) _timers.Remove(t); }

    private sealed class FakeTimer(FakeClock clock, TimerCallback cb, object? state) : ITimer
    {
        public long? Due;
        private long _period = -1;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == Timeout.InfiniteTimeSpan) { Due = null; clock.Remove(this); return true; }
            Due = clock.NowMs + (long)dueTime.TotalMilliseconds;
            _period = period == Timeout.InfiniteTimeSpan ? -1 : (long)period.TotalMilliseconds;
            clock.Add(this);
            return true;
        }

        public void Fire(FakeClock c)
        {
            if (_period > 0) Due = c.NowMs + _period; else { Due = null; c.Remove(this); }
            cb(state);
        }

        public void Dispose() => clock.Remove(this);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
