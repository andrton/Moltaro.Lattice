using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// One group's worth of active IDs. A slot covers the entire attempt, including
// preparation, dependencies and the provider call. A fresh write starts at once;
// a retry or a forwarded request first waits here for its receipt lookup.
// The write lock protects the lists. Only callers outside it wait for a slot.
internal sealed class DurableAdmissions(MemoryBudget budget, TimeProvider time)
{
    private readonly List<DurableAttempt> _active = new(CommitGroup.MaxOperations);
    private readonly List<DurableAttempt> _lookups = [];

    // The status requests that wait for a turn of the store. They hold no slot.
    private readonly List<StatusLookup> _statuses = [];
    private readonly SemaphoreSlim _room = new(CommitGroup.MaxOperations, CommitGroup.MaxOperations);
    private readonly SemaphoreSlim _reserve = new(1, 1);
    private WaitsForPlace _waits = new();
    private bool _stopped;
    private DurableAttempt? _delete;

    // Under the write lock: the oldest generation of an active attempt, long.MaxValue when none is. The turns of the store
    // read it under that lock too, and keep every generation from it on (DurableStore.Candidate, AdmissionState.Advance).
    private long _pinned = long.MaxValue;

    public long Pinned => _pinned;

    public DurableAttempt? Find(LatticeOperationId id)
    {
        foreach (var attempt in _active)
        {
            if (attempt.Identity.Id == id)
            {
                return attempt;
            }
        }

        return null;
    }

    public void Add(DurableAttempt attempt, bool reserved)
    {
        _active.Add(attempt);
        _pinned = Math.Min(_pinned, attempt.Identity.Id.Generation);
        if (attempt.Lookup)
        {
            _lookups.Add(attempt);
        }

        if (reserved)
        {
            _delete = attempt;
        }
    }

    public bool HasWaiting => _lookups.Count != 0;

    // A provider turn takes every waiting lookup, leaving new arrivals for the next turn.
    public List<DurableAttempt> TakeWaiting()
    {
        var waiting = new List<DurableAttempt>(_lookups);
        _lookups.Clear();
        foreach (var attempt in waiting)
        {
            attempt.Write.State = PendingWriteStateEnum.Admitting;
        }

        return waiting;
    }

    public void Add(StatusLookup status) => _statuses.Add(status);

    public void Remove(StatusLookup status) => _statuses.Remove(status);

    // Every status request that waits goes with the lookups of the same turn.
    public List<StatusLookup> TakeStatuses()
    {
        var waiting = new List<StatusLookup>(_statuses);
        _statuses.Clear();
        foreach (var status in waiting)
        {
            status.Taken = true;
        }

        return waiting;
    }

    public bool TryEnter() => _room.Wait(0);

    // Waits for a place, or for the reserve for one delete, until the admission timeout counted from the start
    // of the call or, for a forwarded write, its deadline, whichever comes first (ForwardedDeadline), or until
    // RefuseWaiting: Unavailable then, not executed. A place granted at that instant is given back. mayRepeat: the call
    // brought its ID.
    public async Task ReserveAsync(bool delete, bool mayRepeat, long started, TimeSpan timeout, ForwardedDeadline? deadline,
        CancellationToken cancellationToken)
    {
        var slots = delete ? _reserve : _room;
        var waits = Volatile.Read(ref _waits);
        var remaining = timeout - time.GetElapsedTime(started);
        var left = deadline?.Left(time) ?? TimeSpan.MaxValue;
        var forwarded = left <= remaining;

        // The wait is rounded as ForwardedDeadline.Arm rounds it. Armed once, it reads no clock when it ends, so on the
        // system clock it may end up to a millisecond early.
        var wait = PeerDeadline.TimerDelay(forwarded ? left : remaining);

        if (wait > TimeSpan.Zero)
        {
            using var elapsed = new CancellationTokenSource(wait, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, elapsed.Token, waits.Ended.Token);
            try
            {
                await slots.WaitAsync(linked.Token).ConfigureAwait(false);
                var inTime = time.GetElapsedTime(started) < timeout && (deadline is null || deadline.Value.Left(time) > TimeSpan.Zero);
                if (!linked.IsCancellationRequested && inTime)
                {
                    return;
                }

                slots.Release();
            }
            catch (OperationCanceledException)
            {
                // Report the caller's token below, never the linked token.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (waits.Answer is { } answer)
        {
            throw mayRepeat ? NotConfirmingFailure.OfRepeat(answer) : NotConfirmingFailure.OfNewCall(answer);
        }

        throw forwarded
            ? ForwardedOrigin.DeadlinePassed()
            : new LatticeException(LatticeErrorEnum.Unavailable, "The write could not enter durable admission.");
    }

    public void Leave() => _room.Release();
    public void ReleaseReservation() => _reserve.Release();

    public void Complete(PendingWrite write)
    {
        var id = write.OperationId;
        var attempt = Find(id)!;
        if (attempt == _delete)
        {
            _delete = null;
            ReleaseReservation();
        }

        _active.Remove(attempt);
        _lookups.Remove(attempt);
        if (attempt.Identity.Id.Generation == _pinned)
        {
            _pinned = OldestGeneration();
        }

        Leave();
        attempt.Complete(time);

        // A write answered from its stored receipt never reached its first try: its record is the decoded one,
        // which the budget does not hold (WriteCoordinator.Replay).
        if (attempt.Receipt is null && write.Updates.Bits is { } bits)
        {
            budget.Release(bits);
        }
    }

    // Outside the write lock, at a close or a fault: ends every wait for a place, and every later one.
    public void Stop()
    {
        // Either this finds the waits RefuseWaiting began, or that finds the stop: both exchanges are full fences.
        Interlocked.Exchange(ref _stopped, true);
        _waits.Ended.Cancel();
    }

    // Outside the write lock: refuses the calls that wait for a place now, because the store gave this answer and does not
    // confirm. One that comes later waits anew.
    public void RefuseWaiting(Exception answer)
    {
        var refused = Interlocked.Exchange(ref _waits, new WaitsForPlace());
        refused.Answer = answer;
        refused.Ended.Cancel();
        if (_stopped)
        {
            _waits.Ended.Cancel();
        }
    }

    private long OldestGeneration()
    {
        var oldest = long.MaxValue;
        foreach (var attempt in _active)
        {
            oldest = Math.Min(oldest, attempt.Identity.Id.Generation);
        }

        return oldest;
    }

    // What ends the waits for a place that began while it was the present one.
    private sealed class WaitsForPlace
    {
        public readonly CancellationTokenSource Ended = new();

        // Set before the end when the store does not confirm; null at a close or a fault.
        public Exception? Answer;
    }
}
