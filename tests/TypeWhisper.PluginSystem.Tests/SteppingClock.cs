namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     A clock that only moves when a test advances it. Timers that fall due fire synchronously on
///     the advancing thread, so a test can drive an hourly check without waiting.
/// </summary>
internal sealed class SteppingClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<SteppingTimer> _timers = [];
    private DateTimeOffset _now = start;

    public int ActiveTimerCount
    {
        get
        {
            lock (_gate)
                return _timers.Count;
        }
    }

    public bool HasTimerDueIn(TimeSpan dueIn)
    {
        lock (_gate)
            return _timers.Any(timer => timer.DueAt - _now == dueIn);
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    public void Advance(TimeSpan by)
    {
        SteppingTimer[] due;
        lock (_gate)
        {
            _now += by;
            due = _timers.Where(timer => timer.DueAt <= _now).ToArray();
            foreach (var timer in due)
                timer.Reschedule();
        }

        foreach (var timer in due)
            timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            var timer = new SteppingTimer(this, callback, state, _now + dueTime, period);
            _timers.Add(timer);
            return timer;
        }
    }

    private void Remove(SteppingTimer timer)
    {
        lock (_gate)
            _timers.Remove(timer);
    }

    private sealed class SteppingTimer(
        SteppingClock owner,
        TimerCallback callback,
        object? state,
        DateTimeOffset dueAt,
        TimeSpan interval) : ITimer
    {
        public DateTimeOffset DueAt { get; private set; } = dueAt;

        // Called under the owner's lock. A one-shot timer is parked far in the future.
        public void Reschedule() =>
            DueAt = interval > TimeSpan.Zero ? DueAt + interval : DateTimeOffset.MaxValue;

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() => owner.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
