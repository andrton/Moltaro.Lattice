using Moltaro.Lattice.TestSupport.Diagnostics;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Concurrency;

// Tests move monotonic time and deliver notifications separately. A timer armed at or past
// its due time therefore fires at the next delivery too, where the clock of the system fires
// it at once: a test that has moved the time decides what happens before the notification.
// Change can rearm a one-shot timer even after it has fired. The lock protects registrations and deadlines.
// Run callbacks outside it so they can dispose the timer or take an engine lock.
// Asynchronous disposal joins running callbacks before their owner releases
// resources they use, just as a system timer does.
internal sealed class ControlledTime : TimeProvider
{
    // The least the clock can move by: a test of a bound stands one before it, then at it.
    public static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private readonly Lock _gate = new();
    private readonly HashSet<Expiry> _timers = [];
    private Action? _beforeNextTimestamp;
    private Action? _afterNextTimestamp;
    private Action? _afterFirstTimer;
    private Action? _beforeNextDisposal;
    private long _timestamp;
    private long _utcAdjustment;
    private int _armCount;
    private int _lookCount;

    // The timers that ended before they fell due while the clock stood at _endedAt, and when the nearest of them was due.
    private int _ended;
    private long _endedAt;
    private long _nearestEnded;

    // The move that waits until every timer of its own has ended (AdvanceOnceEndedAsync).
    private (TimeSpan Elapsed, Func<object?, bool> IsWaitedFor, TaskCompletionSource Moved)? _move;

    // The timer that is not made (FailNextTimerAsync).
    private (Func<object?, bool> IsAskedFor, Exception Failure, TaskCompletionSource Failed)? _failing;

    // The clock notes itself for the test that makes it, whose failure then tells how it stood.
    public ControlledTime(Action? afterFirstTimer = null)
    {
        _afterFirstTimer = afterFirstTimer;
        TestClocksAttribute.Note(this);
    }

    // Distinguish the next wait from an earlier one on the same connection.
    public int ArmCount => Volatile.Read(ref _armCount);

    // How often the time was read or a timer armed: a loop that waits by this clock has gone on once it grows.
    public int LookCount => Volatile.Read(ref _lookCount);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() =>
        DateTimeOffset.UnixEpoch.AddTicks(Volatile.Read(ref _timestamp) + Volatile.Read(ref _utcAdjustment));

    // Correct the wall clock without changing the elapsed time of pending waits.
    public void AdjustUtc(TimeSpan adjustment) => Interlocked.Add(ref _utcAdjustment, adjustment.Ticks);

    // Called by whoever reads the clock, each time and before it has the time.
    public Action? BeforeEachTimestamp { get; init; }

    // Called by whoever reads the clock next, before it has the time.
    public void BeforeNextTimestamp(Action callback) => Interlocked.Exchange(ref _beforeNextTimestamp, callback);

    public void OnNextTimestamp(Action callback) => Interlocked.Exchange(ref _afterNextTimestamp, callback);

    public void OnNextTimer(Action callback) => Interlocked.Exchange(ref _afterFirstTimer, callback);

    // Whoever asks for the next timer whose state the condition holds for gets the failure, and no timer is made. Completes
    // once that has happened; every other timer is made as always.
    public Task FailNextTimerAsync(Func<object?, bool> isAskedFor, Exception failure)
    {
        lock (_gate)
        {
            Assert.Null(_failing);
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _failing = (isAskedFor, failure, failed);
            return failed.Task;
        }
    }

    // Called by whoever disposes the next timer, before the timer has gone.
    public void OnNextDisposal(Action callback) => Interlocked.Exchange(ref _beforeNextDisposal, callback);

    public override long GetTimestamp()
    {
        BeforeEachTimestamp?.Invoke();
        Interlocked.Exchange(ref _beforeNextTimestamp, null)?.Invoke();
        var timestamp = Volatile.Read(ref _timestamp);
        Interlocked.Increment(ref _lookCount);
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

    // Whether a timer is armed to fall due the time given from now: tells a wait of a known length from others.
    public bool HasTimerDueIn(TimeSpan dueTime) => TimersDueIn(dueTime) > 0;

    public int TimersDueIn(TimeSpan dueTime)
    {
        lock (_gate)
        {
            var dueAt = Volatile.Read(ref _timestamp) + dueTime.Ticks;
            return _timers.Count(timer => timer.DueAt == dueAt);
        }
    }

    // What is left of the wait that was armed for exactly the time given, however far the clock has moved since, and of the
    // last one to end when there are several; null while none is armed.
    public TimeSpan? LeftOf(TimeSpan dueTime)
    {
        lock (_gate)
        {
            var wait = _timers.Where(timer => timer.Armed && timer.ArmedFor == dueTime).MaxBy(timer => timer.DueAt);
            return wait is null ? null : TimeSpan.FromTicks(wait.DueAt - Volatile.Read(ref _timestamp));
        }
    }

    // Whether a wait is armed for no longer than the time given: tells a pause from the attempts and the windows around it.
    public bool HasWaitUpTo(TimeSpan longest)
    {
        lock (_gate)
        {
            return _timers.Any(timer => timer.Armed && timer.ArmedFor <= longest);
        }
    }

    // Moves the clock once no timer is left whose state the condition holds for: at once, or as a part of the disposal of the
    // last one, so that no other can be armed before the move. A test that looked for such a moment could miss each of them.
    public Task AdvanceOnceEndedAsync(TimeSpan elapsed, Func<object?, bool> isWaitedFor)
    {
        lock (_gate)
        {
            Assert.Null(_move);
            var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _move = (elapsed, isWaitedFor, moved);
            MoveOnceEnded();
            return moved.Task;
        }
    }

    // Under the lock.
    private void MoveOnceEnded()
    {
        if (_move is not { } move || _timers.Any(timer => move.IsWaitedFor(timer.State)))
        {
            return;
        }

        _move = null;
        Advance(move.Elapsed);
        move.Moved.SetResult();
    }

    // How the clock stands. The timers that have ended count too: a test that fails closes its instances first.
    public string Describe()
    {
        lock (_gate)
        {
            var now = Volatile.Read(ref _timestamp);
            var armed = _timers.Where(timer => timer.Armed).Select(timer => timer.DueAt).ToArray();
            var ended = _endedAt == now ? _ended : 0;
            var nearest = armed.Append(ended > 0 ? _nearestEnded : long.MaxValue).Min();
            var due = nearest == long.MaxValue ? "" : $", the nearest due in {TimeSpan.FromTicks(nearest - now)}";

            return $"moved by {TimeSpan.FromTicks(now)} in all, {armed.Length} timers armed on it and {ended} ended before they fell due since it last moved{due}";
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

    // Moves the clock and delivers what is due once so many timers are armed to fall due the time given from now. The
    // engine reads the clock and then arms a timer for what is left: a clock moved in between would leave that timer due
    // too late, on a clock that moves no further.
    public async Task AdvanceOnceArmedAsync(TimeSpan dueTime, TimeSpan elapsed, int timers = 1)
    {
        await Eventually.HoldsAsync(() => TimersDueIn(dueTime) == timers,
            () => $"The clock was not moved by {elapsed}: {TimersDueIn(dueTime)} timers are armed to fall due in {dueTime}, not {timers}.");
        Advance(elapsed);
        DeliverDueTimers();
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
            if (_failing is { } failing && failing.IsAskedFor(state))
            {
                _failing = null;
                failing.Failed.SetResult();
                throw failing.Failure;
            }

            _timers.Add(timer);
            timer.Change(dueTime, period);
        }

        Interlocked.Exchange(ref _afterFirstTimer, null)?.Invoke();
        return timer;
    }

    private sealed class Expiry(ControlledTime owner, TimerCallback callback, object? state) : ITimer
    {
        private long _dueAt;
        private int _running;
        private TaskCompletionSource? _drained;

        public bool Armed => _dueAt != long.MaxValue;

        public long DueAt => _dueAt;

        public TimeSpan ArmedFor { get; private set; }

        public object? State => state;

        public void Notification() => Deliver(queued: true);

        public bool Deliver(bool queued = false)
        {
            lock (owner._gate)
            {
                // A captured callback can run late without consuming a new arm.
                if (!queued)
                {
                    if (!owner._timers.Contains(this) || Volatile.Read(ref owner._timestamp) < _dueAt)
                    {
                        return false;
                    }

                    _dueAt = long.MaxValue;
                }

                _running++;
            }

            try
            {
                callback(state);
                return true;
            }
            finally
            {
                lock (owner._gate)
                {
                    if (--_running == 0)
                    {
                        _drained?.TrySetResult();
                    }
                }
            }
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

                ArmedFor = dueTime;
                _dueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : Volatile.Read(ref owner._timestamp) + dueTime.Ticks;
                if (Armed)
                {
                    Interlocked.Increment(ref owner._armCount);
                    Interlocked.Increment(ref owner._lookCount);
                }

                return true;
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref owner._beforeNextDisposal, null)?.Invoke();
            lock (owner._gate)
            {
                End();
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (owner._gate)
            {
                End();
                if (_running == 0)
                {
                    return ValueTask.CompletedTask;
                }

                _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return new ValueTask(_drained.Task);
            }
        }

        // Under the lock.
        private void End()
        {
            if (!owner._timers.Remove(this))
            {
                return;
            }

            if (Armed)
            {
                CountEnd();
            }

            owner.MoveOnceEnded();
        }

        // Under the lock.
        private void CountEnd()
        {
            var now = Volatile.Read(ref owner._timestamp);

            if (owner._ended == 0 || owner._endedAt != now)
            {
                (owner._ended, owner._endedAt, owner._nearestEnded) = (0, now, long.MaxValue);
            }

            owner._ended++;
            owner._nearestEnded = Math.Min(owner._nearestEnded, _dueAt);
        }
    }
}
