using Moltaro.Lattice.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Positions;

// Tracks the history and coherently published position of one open database, and decides every wait
// for a position. The sequence is on its own cache lines and anyone can read it. A wait that finds its
// position already published decides at once, without registering, taking a lock or sampling the time.
//
// The publication. Pending waiters of one sequence share a target and its signal.
// - A registration writes its target and _lowest under the gate, makes a full fence and reads the
//   sequence. If the sequence covers its target, the wait is reached at the time it read the sequence,
//   and it leaves its target under the gate, wherever the publication has put it.
// - Publish stores the sequence by an interlocked exchange, a full fence, and then reads _lowest. It
//   takes the gate only when _lowest is at or below the sequence, so it takes no lock when no wait is
//   registered; it then moves the reached targets out of the ordered pending set and records when it
//   reached them. A lagging notification does not change that time, and each waiter compares it against
//   its own budget (docs/decisions/session-consistency.md).
// - A registration and a publication each write one place and then read the other's, behind a full
//   fence, so at least one sees the other: the registration finds its sequence, or the publication
//   finds its target.
// The gate protects the targets, waiter counts and the list still waiting for notification. The
// publishing thread takes it inside the lock of the writes; nothing inside the gate takes the lock of
// the writes. Wake detaches the list; no signal is completed by a thread holding either lock.
//
// The outcome. The lifecycle of the instance decides, by the precedence of
// docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance". The database calls WakeAll
// after it sets a mark, outside every lock; a waiter registers under the gate and reads the word after
// that, so a mark set before a wake reaches every waiter, through the wake or through its read. Each
// decision reads its evidence first (the sequence, or the time of reach and the budget spent), then the
// token, then the word. Lost ranks below reach: the follower publishes what it applied before it marks
// the loss, so a decision that finds Lost and no reach looks at its evidence once more, and that look
// is final.
internal sealed class PositionClock
{
    // On lines of its own (SequenceLine).
    private SequenceLine _sequence;

    // The lowest pending target; ulong.MaxValue when none is pending. Written under the gate, and read
    // by Publish without it (see the class).
    private ulong _lowest = ulong.MaxValue;

    private readonly Lock _lock = new();

    // The targets waited for, in their order, and each with its signal and its waiters.
    private readonly SortedSet<ulong> _targets = [];

    private readonly Dictionary<ulong, Target> _byTarget = [];

    private Target? _ready;

    // The lifecycle of the instance, which every decision of a wait reads.
    private readonly InstanceLifecycle _lifecycle;

    private readonly TimeProvider _time;

    public PositionClock(ulong history, InstanceLifecycle lifecycle, TimeProvider? time = null)
    {
        History = history;
        _lifecycle = lifecycle;
        _time = time ?? TimeProvider.System;
    }

    public ulong History { get; }

    // The sequence of the last published position.
    public ulong Sequence => Volatile.Read(ref _sequence.Value);

    // The last published position.
    public LatticePosition Position => At(Sequence);

    // The position of a sequence of this history.
    public LatticePosition At(ulong sequence) => new(History, sequence);

    // HistoryMismatch for a position of another history than this database's, which no wait can reach.
    public void CheckHistory(LatticePosition position)
    {
        if (position.History != History)
        {
            throw OtherHistory();
        }
    }

    // The refusal of a position of another history (CheckHistory), for a decision that ranks it against
    // other conditions before it throws.
    public static LatticeException OtherHistory() =>
        new(LatticeErrorEnum.HistoryMismatch, "The required position belongs to another database history than this database. Start a new session.");

    // The delay of a timer for a remaining time. Timers count whole milliseconds and truncate a fraction,
    // so it is rounded up: a timer never ends a wait early, and a positive fraction never becomes a loop
    // of zero waits. The monotonic clock, not the timer, decides whether the time has run out.
    public static TimeSpan TimerDelay(TimeSpan remaining) =>
        TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds));

    // Under the lock of the writes: publishes the coherent sequence and records first reach for the
    // targets it covers, taking the gate only when a target may be covered (see the class). Wake notifies
    // their waiters after the publishing thread leaves the lock.
    public void Publish(ulong sequence)
    {
        // The exchange is a full fence: the read of _lowest after it sees every registration that read
        // the sequence before this store (see the class).
        Interlocked.Exchange(ref _sequence.Value, sequence);

        if (Volatile.Read(ref _lowest) > sequence)
        {
            return;
        }

        lock (_lock)
        {
            // The waiters of the target that made _lowest may have left since it was read.
            if (_targets.Count == 0 || _targets.Min > sequence)
            {
                return;
            }

            var reachedAt = _time.GetTimestamp();
            var ready = _ready;

            while (_targets.Count > 0 && _targets.Min <= sequence)
            {
                var target = Take(_targets.Min);
                target.ReachedAt = reachedAt;
                target.Next = ready;

                if (ready is not null)
                {
                    ready.Previous = target;
                }

                ready = target;
            }

            Volatile.Write(ref _ready, ready);
            UpdateLowest();
        }
    }

    // After the publication: notifies the reached targets, outside the lock of the writes and the gate.
    public void Wake()
    {
        if (Volatile.Read(ref _ready) is null)
        {
            return;
        }

        Target? reached;

        lock (_lock)
        {
            reached = DetachReady();
        }

        Complete(reached);
    }

    // After the database set a mark of the lifecycle, outside every lock: completes every target, so
    // that each waiter decides again with the mark (see the class). Only a mark wakes them all: a target
    // taken here is no longer reached by a publication.
    public void WakeAll()
    {
        Target? taken;

        lock (_lock)
        {
            taken = DetachReady();

            while (_targets.Count > 0)
            {
                var target = Take(_targets.Min);
                target.Next = taken;
                taken = target;
            }

            UpdateLowest();
        }

        Complete(taken);
    }

    // Completes when the position is published: at once for a position up to the last published one.
    // The decision at the call (see the class): cancelled, then Closed (ObjectDisposedException), then
    // Faulted or not Ready (Unavailable), then a position of another history (HistoryMismatch), then
    // reached, then the loss of the master (SynchronizationTimeout); otherwise the wait registers
    // (WaitForLaterAsync). Each ends only the wait. Every outcome but the token's is thrown at the call.
    public ValueTask WaitAsync(LatticePosition position, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var sequence = Sequence;
        var state = _lifecycle.Read();

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        state.ThrowIfNotReady();
        CheckHistory(position);

        if (position.Sequence <= sequence)
        {
            return ValueTask.CompletedTask;
        }

        if (state.IsLost)
        {
            // The follower publishes what it applied before it marks the loss: this look is final.
            if (position.Sequence <= Sequence)
            {
                return ValueTask.CompletedTask;
            }

            throw Lost(position);
        }

        return new ValueTask(WaitForLaterAsync(position, timeout, cancellationToken));
    }

    // For a write, when it is admitted and before it runs: binds a session that has no position yet to
    // this history, at the last published position, which every operation here has reached, and refuses
    // with HistoryMismatch a session bound to another history; the first read or write with a session
    // binds it (LatticeSession). A session of this history keeps its position. It is one step for the
    // session: a position, once a session has one, keeps its history, so the check of one read here
    // holds; and Advance takes the lock of the session and refuses a position of another history, so a
    // session another database binds after it was read empty here is refused by Advance.
    public void Bind(LatticeSession session)
    {
        if (session.MinPosition is { } position)
        {
            CheckHistory(position);
        }
        else
        {
            session.Advance(Position);
        }
    }

    // Completes when the position the session depends on is published, with the session's timeout or
    // the given one. A session without a position needs no wait: cancelled, then the state of the
    // instance, as at the call of a wait, and otherwise at once.
    public ValueTask WaitAsync(LatticeSession session, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (session.MinPosition is { } minPosition)
        {
            return WaitAsync(minPosition, session.SynchronizationTimeout ?? timeout, cancellationToken);
        }

        var state = _lifecycle.Read();

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        state.ThrowIfNotReady();

        return ValueTask.CompletedTask;
    }

    private static LatticeException Lost(LatticePosition position) =>
        new(LatticeErrorEnum.SynchronizationTimeout, $"This child has lost its master and cannot reach position {position}.");

    private static LatticeException TimedOut(LatticePosition position, TimeSpan timeout) =>
        new(LatticeErrorEnum.SynchronizationTimeout, $"This node did not reach position {position} within the synchronization deadline of {timeout}.");

    private static LatticeException ClosedWhileWaiting() =>
        new(LatticeErrorEnum.Unavailable, "The database was closed while the operation was waiting for a position.");

    // The decision of a registered wait (see the class), from the evidence its caller read: the time of
    // reach, null when the target was not reached, and the budget left. Then the token, then the word:
    // Closed, then Faulted (Unavailable), then cancelled, then reached within the budget, then the loss of
    // the master, then the budget spent (SynchronizationTimeout). True when the wait succeeded, false when
    // it waits on; it throws every other outcome. A signal or a timer can resume the wait before the
    // callback of the token runs, so the token is read here and not taken from how the wait resumed.
    private bool Decide(LatticePosition position, TimeSpan timeout, long started, Target? target, long? reachedAt, TimeSpan remaining,
        CancellationToken cancellationToken)
    {
        var cancelled = cancellationToken.IsCancellationRequested;
        var state = _lifecycle.Read();

        if (state.IsClosed)
        {
            throw ClosedWhileWaiting();
        }

        if (state.IsFaulted)
        {
            throw InstanceLifecycle.FaultedRefusal();
        }

        if (cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (reachedAt is null && state.IsLost && target is not null)
        {
            // The follower publishes what it applied before it marks the loss: this look is final.
            lock (_lock)
            {
                reachedAt = target.ReachedAt;
            }
        }

        if (reachedAt is { } stamp)
        {
            if (ReachedInTime(started, stamp, timeout))
            {
                return true;
            }

            throw TimedOut(position, timeout);
        }

        if (state.IsLost)
        {
            throw Lost(position);
        }

        if (remaining <= TimeSpan.Zero)
        {
            throw TimedOut(position, timeout);
        }

        return false;
    }

    // Completes the signals of the targets taken, outside the lock.
    private static void Complete(Target? reached)
    {
        for (var target = reached; target is not null; target = target.Next)
        {
            target.Signal.TrySetResult();
        }
    }

    private async Task WaitForLaterAsync(LatticePosition position, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var target = Enter(position.Sequence, out var observedAt);

        if (target is null)
        {
            // The sequence covered the target at its registration. Only the time it observed the
            // published position can prove that its own budget was met.
            Decide(position, timeout, started, target: null, observedAt, TimeSpan.Zero, cancellationToken);

            return;
        }

        try
        {
            while (true)
            {
                long? reachedAt;
                TimeSpan remaining;

                // Reaching the target and observing an expired budget are ordered by the same gate.
                lock (_lock)
                {
                    reachedAt = target.ReachedAt;
                    remaining = reachedAt.HasValue ? TimeSpan.Zero : timeout - _time.GetElapsedTime(started);
                }

                if (Decide(position, timeout, started, target, reachedAt, remaining, cancellationToken))
                {
                    return;
                }

                try
                {
                    await target.Signal.Task.WaitAsync(TimerDelay(remaining), _time, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // The signal can still be pending after a coherent publication: the next round
                    // decides even when timer delivery won.
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // A mark can be in the lifecycle while its wake is still pending, and it outranks the
                    // token: the next round decides.
                }
            }
        }
        finally
        {
            Leave(target);
        }
    }

    // GetElapsedTime rounds to TimeSpan ticks. Compare in timestamp units so the last timestamp at
    // or before the deadline and the first after it stay distinct.
    private bool ReachedInTime(long started, long stamp, TimeSpan timeout) =>
        (Int128)(stamp - started) * TimeSpan.TicksPerSecond <= (Int128)timeout.Ticks * _time.TimestampFrequency;

    // The registration (see the class): returns the registered target, or null with the time it observed
    // the sequence when the sequence covers the target, which it then leaves.
    private Target? Enter(ulong sequence, out long observedAt)
    {
        Target? target;

        lock (_lock)
        {
            if (!_byTarget.TryGetValue(sequence, out target))
            {
                target = new Target(sequence);
                _byTarget.Add(sequence, target);
                _targets.Add(sequence);

                if (sequence < _lowest)
                {
                    Volatile.Write(ref _lowest, sequence);
                }
            }

            target.Waiters++;
        }

        // The write of _lowest before the read of the sequence (see the class).
        Interlocked.MemoryBarrier();

        if (sequence <= Sequence)
        {
            observedAt = _time.GetTimestamp();
            Leave(target);

            return null;
        }

        observedAt = default;

        return target;
    }

    // The last waiter removes its target from the pending set or from the ready list. A detached
    // target belongs to the thread that will notify it and is no longer linked to the clock.
    private void Leave(Target target)
    {
        lock (_lock)
        {
            if (--target.Waiters > 0)
            {
                return;
            }

            if (target.Taken)
            {
                RemoveReady(target);
            }
            else
            {
                _byTarget.Remove(target.Sequence);
                _targets.Remove(target.Sequence);
                UpdateLowest();
            }
        }
    }

    // Under the gate: takes a target out of the pending set.
    private Target Take(ulong sequence)
    {
        var target = _byTarget[sequence];

        _byTarget.Remove(sequence);
        _targets.Remove(sequence);
        target.Taken = true;

        return target;
    }

    // Under the gate: a detached chain retains Next for notification. Clearing Previous separates it
    // from the live list so a waiter leaving cannot modify the detached chain.
    private Target? DetachReady()
    {
        var ready = _ready;
        Volatile.Write(ref _ready, null);

        for (var target = ready; target is not null; target = target.Next)
        {
            target.Previous = null;
        }

        return ready;
    }

    // Under the gate: unlinks the target if it still belongs to the ready list.
    private void RemoveReady(Target target)
    {
        if (target.Previous is { } previous)
        {
            previous.Next = target.Next;
        }
        else if (ReferenceEquals(_ready, target))
        {
            Volatile.Write(ref _ready, target.Next);
        }
        else
        {
            return;
        }

        if (target.Next is { } next)
        {
            next.Previous = target.Previous;
        }

        target.Next = null;
        target.Previous = null;
    }

    // Under the gate: a publication can test for reached targets without the gate and without traversing
    // the set (Publish).
    private void UpdateLowest() => Volatile.Write(ref _lowest, _targets.Count > 0 ? _targets.Min : ulong.MaxValue);

    // One target and the signal its waiters share. The gate protects its mutable fields while linked
    // to the clock. After detach, the thread notifying the chain owns Next.
    private sealed class Target(ulong sequence)
    {
        public ulong Sequence { get; } = sequence;

        public TaskCompletionSource Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Waiters { get; set; }

        public bool Taken { get; set; }

        public long? ReachedAt { get; set; }

        public Target? Next { get; set; }

        public Target? Previous { get; set; }
    }
}
