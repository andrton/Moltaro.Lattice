using System.Collections.Concurrent;

namespace Moltaro.Lattice.Engine;

// A clock that stands still at the instant it was made, for a node of a test that nothing may happen to by time
// (EngineTestInputs.Time): no timer falls due, except one armed for no time at all, which fires once at once, on the pool,
// as on the clock of the system. It holds an armed timer until that is stopped or disposed, so that a test that looks for
// what an instance still holds finds a timer nobody ended. The clock of the system lives as long as the process and this
// one only as long as somebody holds it: a timer that nothing but its clock keeps alive goes unseen here.
internal sealed class StillTime : TimeProvider
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    // The armed timers, each of which keeps its callback and its state alive.
    private readonly ConcurrentDictionary<ITimer, bool> _armed = [];

    public override DateTimeOffset GetUtcNow() => _now;

    public override long GetTimestamp() => 0;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new StillTimer(_armed, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class StillTimer(ConcurrentDictionary<ITimer, bool> armed, TimerCallback callback, object? state) : ITimer
    {
        // Fires what is due at once, and is armed for nothing else.
        private readonly ITimer _atOnce = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        // Between a change and the end of the timer, so that one that has ended is not held.
        private readonly Lock _gate = new();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                if (!_atOnce.Change(dueTime == TimeSpan.Zero ? TimeSpan.Zero : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan))
                {
                    return false;
                }

                if (dueTime == TimeSpan.Zero || dueTime == Timeout.InfiniteTimeSpan)
                {
                    armed.TryRemove(this, out _);
                }
                else
                {
                    armed.TryAdd(this, true);
                }

                return true;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _atOnce.Dispose();
                armed.TryRemove(this, out _);
            }
        }

        // Ends once a callback that runs has ended, as a timer of the system does.
        public ValueTask DisposeAsync()
        {
            Dispose();
            return _atOnce.DisposeAsync();
        }
    }
}
