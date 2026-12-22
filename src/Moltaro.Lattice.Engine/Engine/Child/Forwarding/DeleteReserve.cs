using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child.Forwarding;

// The reserve for one delete of a child (docs/design/milestone-1-engine-contract.md, "A write through a
// child"): bytes of its headroom (Headroom.ChildDeleteReserveBytes) that the budget lends to the single delete
// that holds it. One delete holds it, from its reservations until its request is released
// (ForwardedCall.ReleaseRequest); another waits for it until its deadline or its token.
internal sealed class DeleteReserve(MemoryBudget budget, TimeSpan timeout, TimeProvider time)
{
    private readonly SemaphoreSlim _holder = new(1, 1);

    private readonly CancellationTokenSource _stopping = new();

    // Takes the reserve, waiting while another delete holds it until the timeout has passed since the call
    // started, on the clock given: Unavailable, not executed, then; OperationCanceledException for the token,
    // and once the child has lost its master or closed (Stop). True when it waited.
    public async Task<bool> TakeAsync(long started, CancellationToken cancellationToken)
    {
        if (_holder.Wait(0, CancellationToken.None))
        {
            return false;
        }

        var left = timeout - time.GetElapsedTime(started);
        if (left <= TimeSpan.Zero)
        {
            throw NotTaken();
        }

        // Armed once, the deadline reads no clock when it ends, so on the system clock it may end up to a millisecond early.
        using var deadline = new CancellationTokenSource(PeerDeadline.TimerDelay(left), time);
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token, _stopping.Token);

        try
        {
            await _holder.WaitAsync(ends.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _stopping.Token.ThrowIfCancellationRequested();

            throw NotTaken();
        }

        return true;
    }

    // For the delete that holds the reserve: reserves the bytes within the limit and the reserve, after what the
    // child keeps idle (MemoryBudget.TryReserveTakingIdle).
    public bool TryReserve(long bytes)
    {
        budget.OpenReserve();

        try
        {
            return budget.TryReserveTakingIdle(bytes);
        }
        finally
        {
            budget.CloseReserve();
        }
    }

    // The delete that held the reserve has released what it reserved.
    public void Return() => _holder.Release();

    // The child has lost its master, at its close too (Forwarder.LoseMaster): a delete that waits for the reserve
    // stops waiting, and its call is decided again.
    public void Stop() => _stopping.Cancel();

    private LatticeException NotTaken() =>
        new(LatticeErrorEnum.Unavailable,
            $"Another delete held the memory this child keeps for one delete for the slow peer timeout of {timeout}: the write was not executed.");
}
