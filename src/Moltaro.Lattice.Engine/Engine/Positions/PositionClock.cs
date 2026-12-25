using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Positions;

// Tracks the history and coherently published position of one open database, and decides every wait for a position. The
// protocol of a publication and a registration, the decision of a wait and a changed line of leaderships are in
// docs/design/write-path.md, "Waiting for a published position". The gate protects the targets, their waiters and the list
// that waits for notification; it is taken inside the lock of the writes, never around it, and no signal is completed
// under either.
internal sealed class PositionClock
{
    // On lines of its own (SequenceLine).
    private SequenceLine _sequence;

    // The lowest pending target; ulong.MaxValue when none is pending that a publication can reach. Written under the gate, and read
    // by Publish without it (see the design).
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

    // The leaderships that wrote the history; a MemoryOnly master has none. Set before the first publication under them.
    private LeadershipLine _leaderships = LeadershipLine.Empty;

    public LeadershipLine Leaderships
    {
        get => Volatile.Read(ref _leaderships);
        init => _leaderships = value;
    }

    // Whether the node follows a master, so that its line can lack a leadership its master's has.
    public bool Follows { get; init; }

    // The sequence of the last published position.
    public ulong Sequence => Volatile.Read(ref _sequence.Value);

    // The last published position. The sequence is read first and the line after it: a line is set before the first
    // publication under it, so the one read holds the leadership of the sequence.
    public LatticePosition Position => At(Sequence);

    // The position of a sequence of this history, which names the leadership that wrote it.
    public LatticePosition At(ulong sequence) => Leaderships.PositionOf(History, sequence);

    // The refusal of a position, or of an operation, of another history.
    public static LatticeException OtherHistory() =>
        new(LatticeErrorEnum.HistoryMismatch, "The required position belongs to another database history than this database.");

    // The one rule of a position, for every wait (docs/decisions/session-consistency.md, "A position names its leadership"):
    // the sequence whose publication reaches it, or HistoryMismatch. A child that does not know the leadership may be behind
    // the master that gave the position, so there no publication reaches it and the wait ends as for one that does not come.
    private ulong SequenceToReach(LatticePosition position, LeadershipLine leaderships)
    {
        if (position.History != History)
        {
            throw OtherHistory();
        }

        return leaderships.EndOf(position.Leadership) switch
        {
            { } end when position.Sequence <= end => position.Sequence,
            null when Follows => ulong.MaxValue,
            _ => throw new LatticeException(LatticeErrorEnum.HistoryMismatch,
                $"Position {position} does not belong to what this database holds: a failover of the store lost its write, or too many masters have written since for the store to tell."),
        };
    }

    // Under the lock of the writes: publishes the coherent sequence and records first reach for the
    // targets it covers, taking the gate only when a target may be covered (see the design). Wake notifies
    // their waiters after the publishing thread leaves the lock.
    public void Publish(ulong sequence)
    {
        // The exchange is a full fence: the read of _lowest after it sees every registration that read
        // the sequence before this store (see the design).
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

    // For a child that has come back, before it publishes anything of its new connection: the line of its master, which
    // the waits are decided with again when it is another one (see the design).
    public void Continue(LeadershipLine leaderships)
    {
        if (leaderships.Matches(_leaderships))
        {
            return;
        }

        Target? taken;

        lock (_lock)
        {
            // In the hold that takes the targets: one registered with the new line is not among them.
            Volatile.Write(ref _leaderships, leaderships);
            taken = TakeAll();
        }

        Complete(taken);
    }

    // After the database set a mark of the lifecycle, outside every lock: completes every target, so that each waiter
    // decides again (see the design).
    public void WakeAll()
    {
        Target? taken;

        lock (_lock)
        {
            taken = TakeAll();
        }

        Complete(taken);
    }

    // Completes when the position is published: at once for a position up to the last published one.
    // The decision at the call (see the design): cancelled, then Closed (ObjectDisposedException), then
    // Faulted or not Ready (Unavailable), then a position that does not belong (HistoryMismatch), then
    // reached; otherwise the wait registers (WaitForLaterAsync). Each ends only the wait. Every outcome but
    // the token's is thrown at the call.
    public ValueTask WaitAsync(LatticePosition position, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var sequence = Sequence;
        var state = _lifecycle.Read();

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        state.ThrowIfNotReady();

        return SequenceToReach(position, Leaderships) <= sequence
            ? ValueTask.CompletedTask
            : new ValueTask(WaitForLaterAsync(position, timeout, cancellationToken));
    }

    private static LatticeException TimedOut(LatticePosition position, TimeSpan timeout) =>
        new(LatticeErrorEnum.SynchronizationTimeout, $"This node did not reach position {position} within the synchronization deadline of {timeout}.");

    private static LatticeException ClosedWhileWaiting() =>
        new(LatticeErrorEnum.Unavailable, "The database was closed while the operation was waiting for a position.");

    // The decision of a registered wait (see the design), from the evidence its caller read: the time of
    // reach, null when the target was not reached, and the budget left. Then the token, then the word:
    // Closed, then Faulted (Unavailable), then cancelled, then reached within the budget, then the budget
    // spent (SynchronizationTimeout). True when the wait succeeded, false when it waits on; it throws every
    // other outcome. A signal or a timer can resume the wait before the callback of the token runs, so the
    // token is read here and not taken from how the wait resumed.
    private bool Decide(LatticePosition position, TimeSpan timeout, long started, long? reachedAt, TimeSpan remaining,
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

        if (reachedAt is { } stamp)
        {
            if (ReachedInTime(started, stamp, timeout))
            {
                return true;
            }

            throw TimedOut(position, timeout);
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

    // Its budget runs from the call, over every line of leaderships it is decided with.
    private async Task WaitForLaterAsync(LatticePosition position, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();

        bool reached;

        do
        {
            reached = await WaitUnderOneLineAsync(position, started, timeout, cancellationToken).ConfigureAwait(false);
        }
        while (!reached);
    }

    // One registration, with the line of leaderships in force: true when the position is reached, false when another line
    // has come and the wait is decided again with that one; it throws every other outcome.
    private async Task<bool> WaitUnderOneLineAsync(LatticePosition position, long started, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var leaderships = Leaderships;
        var target = Enter(SequenceToReach(position, leaderships), out var observedAt);

        if (target is null)
        {
            if (leaderships != Leaderships)
            {
                return false;
            }

            // The sequence covered the target at its registration. Only the time it observed the
            // published position can prove that its own budget was met.
            return Decide(position, timeout, started, observedAt, TimeSpan.Zero, cancellationToken);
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

                if (leaderships != Leaderships)
                {
                    return false;
                }

                if (Decide(position, timeout, started, reachedAt, remaining, cancellationToken))
                {
                    return true;
                }

                try
                {
                    await target.Signal.Task.WaitAsync(PeerDeadline.TimerDelay(remaining), _time, cancellationToken).ConfigureAwait(false);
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

    // The registration (see the design): returns the registered target, or null with the time it observed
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

        // The write of _lowest before the read of the sequence (see the design).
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

    // Under the gate: the reached targets and all pending ones, which no publication reaches from now on.
    private Target? TakeAll()
    {
        var taken = DetachReady();

        while (_targets.Count > 0)
        {
            var target = Take(_targets.Min);
            target.Next = taken;
            taken = target;
        }

        UpdateLowest();

        return taken;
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
