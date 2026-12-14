using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Hashing;

namespace Moltaro.Lattice.Engine.Writes;

// Active IDs only. The write lock protects the index and its separate slot
// for a delete when the budget cannot grow. A caller waiting for that slot
// owns its input, holds no locks and can withdraw before admission.
internal sealed class DurableAdmissions(MemoryBudget budget, TimeProvider time)
{
    private static readonly IEqualityComparer<(LatticeOperationId Id, DurableAttempt? Attempt)> ById =
        EqualityComparer<(LatticeOperationId Id, DurableAttempt? Attempt)>.Create(
            static (left, right) => left.Id == right.Id,
            static entry => entry.Id.GetHashCode());

    private readonly ChargedSet<(LatticeOperationId Id, DurableAttempt? Attempt)> _active = new(ById, budget);
    private readonly SemaphoreSlim _reserve = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private DurableAttempt? _delete;

    public DurableAttempt? Find(LatticeOperationId id)
    {
        if (_delete?.Identity.Id == id)
        {
            return _delete;
        }

        return _active.TryGet((id, null), out var entry) ? entry.Attempt : null;
    }

    public void Add(DurableAttempt attempt, bool reserved)
    {
        if (reserved)
        {
            _delete = attempt;
        }
        else
        {
            _active.Add((attempt.Identity.Id, attempt));
        }
    }

    public async Task ReserveAsync(long started, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var remaining = timeout - time.GetElapsedTime(started);
        if (remaining > TimeSpan.Zero)
        {
            using var elapsed = new CancellationTokenSource(remaining, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, elapsed.Token, _stopping.Token);
            try
            {
                await _reserve.WaitAsync(linked.Token).ConfigureAwait(false);
                if (time.GetElapsedTime(started) < timeout)
                {
                    return;
                }

                _reserve.Release();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new LatticeException(LatticeErrorEnum.Unavailable, "The single-delete reserve was unavailable before admission.");
    }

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
        else
        {
            _active.Remove((id, null));
        }

        attempt.Complete(time);
        if (write.Updates.Bits is { } bits)
        {
            budget.Release(bits);
        }
    }

    public void ReportHeld(List<HeldArray> held) => _active.ReportHeld(held);

    public void Stop() => _stopping.Cancel();
    public void Clear() => _active.Release();
}
