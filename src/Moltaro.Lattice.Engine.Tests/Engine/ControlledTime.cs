namespace Moltaro.Lattice.Engine.Tests.Engine;

// Tests move monotonic time and deliver notifications separately. Change can rearm a
// one-shot timer even after it has fired. The lock protects registrations and deadlines.
// Run the callback outside it so that it can dispose the timer or take an engine lock.
internal sealed class ControlledTime(Action? afterFirstTimestamp = null, Action? afterFirstTimer = null) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly HashSet<Expiry> _timers = [];
    private Action? _afterNextTimestamp = afterFirstTimestamp;
    private Action? _afterFirstTimer = afterFirstTimer;
    private long _timestamp;
    private int _armCount;

    // Distinguish the next wait from an earlier one on the same connection.
    public int ArmCount => Volatile.Read(ref _armCount);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public void OnNextTimestamp(Action callback) => Interlocked.Exchange(ref _afterNextTimestamp, callback);

    public override long GetTimestamp()
    {
        var timestamp = Volatile.Read(ref _timestamp);
        Interlocked.Exchange(ref _afterNextTimestamp, null)?.Invoke();

        return timestamp;
    }

    public int LiveTimers
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count;
            }
        }
    }

    public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _timestamp, elapsed.Ticks);

    public int ArmedTimers
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count(timer => timer.Armed);
            }
        }
    }

    // Capture the scheduled notification separately from delivery. Once queued, an
    // old callback may run even after a subsequent Change or Dispose.
    public Action QueueNotification()
    {
        lock (_gate)
        {
            return Assert.Single(_timers, timer => timer.Armed).Notification;
        }
    }

    public int DeliverDueTimers()
    {
        Expiry[] timers;
        lock (_gate)
        {
            timers = [.. _timers];
        }

        return timers.Count(timer => timer.Deliver());
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Expiry(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
            timer.Change(dueTime, period);
        }

        Interlocked.Exchange(ref _afterFirstTimer, null)?.Invoke();
        return timer;
    }

    private sealed class Expiry(ControlledTime owner, TimerCallback callback, object? state) : ITimer
    {
        private long _dueAt;

        public bool Armed => _dueAt != long.MaxValue;

        public void Notification() => callback(state);

        public bool Deliver()
        {
            lock (owner._gate)
            {
                if (!owner._timers.Contains(this) || Volatile.Read(ref owner._timestamp) < _dueAt)
                {
                    return false;
                }

                _dueAt = long.MaxValue;
            }

            Notification();
            return true;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            lock (owner._gate)
            {
                if (!owner._timers.Contains(this))
                {
                    return false;
                }

                _dueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : Volatile.Read(ref owner._timestamp) + dueTime.Ticks;
                if (Armed)
                {
                    Interlocked.Increment(ref owner._armCount);
                }

                return true;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
