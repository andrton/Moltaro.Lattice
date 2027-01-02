using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// The writes of a group whose callers are told that the outcome is unknown, until the store says whether it holds the
// group (WriteCoordinator.SettleAsync). Telling a caller and letting go of what its write holds are two moments: between
// them the group keeps its place, its memory, its unique values, its IDs, its inputs and the locks of its callers.
internal sealed class ToldGroup
{
    private readonly MemoryBudget _budget;

    private readonly Dictionary<PendingWrite, Answer> _writes;
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // What the inputs of the batches made here are charged, which their calls would give back when they end.
    private long _batchInputs;

    // Under the lock: builds the answer of every caller, and only then takes the writes over from their ordinary end, which
    // nothing can fail. So a group whose answers cannot be built is still whole, and ends as any other of unknown outcome. The
    // writes stay dispatched. cause is the last answer of the store; beforeRefusal is for the tests of the engine
    // (EngineTestInputs.BeforeToldRefusal).
    public ToldGroup(IReadOnlyList<PreparedWrite> group, MemoryBudget budget, Exception? cause, Action<Task> observe, Action? beforeRefusal)
    {
        _budget = budget;
        _writes = new Dictionary<PendingWrite, Answer>(group.Count);
        var madeHere = false;
        foreach (var prepared in group)
        {
            var write = prepared.Write;
            beforeRefusal?.Invoke();
            var refusal = NotConfirmingFailure.OfSentWrite(cause);
            refusal.OperationId = write.OperationId;
            _writes.Add(write, new Answer(refusal, write.Forwarded));
            madeHere |= write.Forwarded is null;
        }

        // A caller made here can release its locks as soon as it has its answer, so what those locks wait for is registered
        // before anyone is told. Not before every answer is built, since nobody would settle it after a failure. A forwarded
        // write stays registered with its connection, which does the same.
        if (madeHere)
        {
            observe(_settled.Task);
        }

        foreach (var prepared in group)
        {
            prepared.Write.LetGoOfOrigin();
        }
    }

    // After the lock, the first moment: gives each caller its one answer. None of these steps fails, so that each caller has
    // its own whatever becomes of the one before (ForwardedOrigin.Tell, PendingWrite.CompleteCall). beforeAnswer is for the
    // tests of the engine (EngineTestInputs.BeforeToldAnswer).
    public void Tell(Action? beforeAnswer)
    {
        foreach (var (write, answer) in _writes)
        {
            if (answer.Origin is { } origin)
            {
                origin.Tell(answer.Refusal);
            }
            else
            {
                _batchInputs += write.Keys?.Charge?.TakeAll() ?? 0;
                write.CompleteCall(answer.Refusal, beforeAnswer);
            }
        }
    }

    // Takes its writes out of the chain of those whose outcome is given after the lock: their callers have their answer.
    public void TakeFrom(ref PendingWrite? ended)
    {
        var write = ended;
        ended = null;
        while (write is not null)
        {
            var next = write.NextEnded;
            write.NextEnded = null;
            if (!_writes.ContainsKey(write))
            {
                write.NextEnded = ended;
                ended = write;
            }

            write = next;
        }
    }

    // After the lock, the second moment, once the writes have ended: lets go of all they held, as the outcome of any other
    // write does (WriteCoordinator.GiveOutcome). The budget first: it ends with the instance, once the last write has left
    // the barrier.
    public void LetGo()
    {
        _budget.Release(_batchInputs);
        foreach (var (write, answer) in _writes)
        {
            write.Registration.Unregister();
            write.LetGoOfInputs();
            answer.Origin?.ReleaseInput();
            write.LeaveBarrier();
        }

        _settled.SetResult();
    }

    // What the caller of a write is told, and what forwarded the write, null for one made on this instance.
    private readonly record struct Answer(LatticeException Refusal, ForwardedOrigin? Origin);
}
