using System.Collections.Concurrent;

namespace Moltaro.Lattice.Engine;

// A clock that stands still at the instant it was made, for a node of a test that nothing may happen to by time
// (EngineTestInputs.Time): no timer falls due. It holds an armed timer until that is stopped or disposed, as the system
// does, so that a test that looks for what an instance still holds finds a timer nobody ended.
internal sealed class StillTime : TimeProvider
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    // The armed timers, with the callback and the state that each keeps alive.
    private readonly ConcurrentDictionary<ITimer, (TimerCallback, object?)> _armed = [];

    public override DateTimeOffset GetUtcNow() => _now;

    public override long GetTimestamp() => 0;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new NeverDue(_armed, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class NeverDue(ConcurrentDictionary<ITimer, (TimerCallback, object?)> armed, TimerCallback callback, object? state) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                armed.TryRemove(this, out _);
            }
            else
            {
                armed.TryAdd(this, (callback, state));
            }

            return true;
        }

        public void Dispose() => armed.TryRemove(this, out _);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
