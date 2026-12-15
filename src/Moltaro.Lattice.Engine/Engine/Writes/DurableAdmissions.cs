using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// One group's worth of active IDs. A slot covers the entire attempt, including
// preparation, dependencies and the provider call. A fresh write starts at once;
// a retry or a forwarded request first waits here for its receipt lookup.
// The write lock protects both lists. Only callers outside it wait for a slot.
internal sealed class DurableAdmissions(MemoryBudget budget, TimeProvider time)
{
    private readonly List<DurableAttempt> _active = new(CommitGroup.MaxOperations);
    private readonly List<DurableAttempt> _lookups = [];
    private readonly SemaphoreSlim _room = new(CommitGroup.MaxOperations, CommitGroup.MaxOperations);
    private readonly SemaphoreSlim _reserve = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private DurableAttempt? _delete;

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

    public bool TryEnter() => _room.Wait(0);

    public async Task ReserveAsync(bool delete, long started, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var slots = delete ? _reserve : _room;
        var remaining = timeout - time.GetElapsedTime(started);
        if (remaining > TimeSpan.Zero)
        {
            using var elapsed = new CancellationTokenSource(remaining, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, elapsed.Token, _stopping.Token);
            try
            {
                await slots.WaitAsync(linked.Token).ConfigureAwait(false);
                if (!linked.IsCancellationRequested && time.GetElapsedTime(started) < timeout)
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
        throw new LatticeException(LatticeErrorEnum.Unavailable, "The write could not enter durable admission.");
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
        Leave();
        attempt.Complete(time);
        if (write.Updates.Bits is { } bits)
        {
            budget.Release(bits);
        }
    }

    public void Stop() => _stopping.Cancel();
}
