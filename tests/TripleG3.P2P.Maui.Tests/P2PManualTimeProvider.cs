namespace TripleG3.P2P.Maui.Tests;

internal sealed class P2PManualTimeProvider : TimeProvider
{
    private readonly object gate = new();
    private readonly List<Timer> timers = [];
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;
    internal TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (gate) return now.UtcTicks; }
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        lock (gate) { timers.Add(timer); timer.Set(dueTime, period); }
        TimerCreated.TrySetResult();
        return timer;
    }
    internal void Advance(TimeSpan elapsed)
    {
        Timer[] due;
        lock (gate)
        {
            now += elapsed;
            due = timers.Where(timer => timer.Due <= now).ToArray();
            foreach (var timer in due) timer.ScheduleNext();
        }
        foreach (var timer in due) timer.Fire();
    }
    private sealed class Timer(P2PManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        internal DateTimeOffset Due = DateTimeOffset.MaxValue;
        private TimeSpan repeat;
        internal void Set(TimeSpan dueTime, TimeSpan period)
        {
            repeat = period;
            Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : owner.now + dueTime;
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) { lock (owner.gate) Set(dueTime, period); return true; }
        internal void ScheduleNext() => Due = repeat <= TimeSpan.Zero ? DateTimeOffset.MaxValue : owner.now + repeat;
        internal void Fire() => callback(state);
        public void Dispose() { lock (owner.gate) owner.timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
