using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// The writes of a group whose callers are told that the outcome is unknown, until the store says whether it holds the
// group (WriteCoordinator.SettleAsync). Telling a caller and letting go of what its write holds are two moments: between
// them the group keeps its place, its memory, its unique values, its IDs, its inputs and the locks of its callers.
internal sealed class ToldGroup
{
    private readonly MemoryBudget _budget;

    // Each write with what forwarded it, null for one made on this instance.
    private readonly Dictionary<PendingWrite, ForwardedOrigin?> _writes;
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // What the inputs of the batches made here are charged, which their calls would give back when they end.
    private long _batchInputs;

    // For the tests of the engine: EngineTestInputs.BeforeToldRefusal and BeforeToldLocks.
    public Action? BeforeRefusal { get; init; }

    public Action? BeforeLocks { get; init; }

    // Under the lock. The writes stay dispatched.
    public ToldGroup(IReadOnlyList<PreparedWrite> group, MemoryBudget budget)
    {
        _budget = budget;
        _writes = new Dictionary<PendingWrite, ForwardedOrigin?>(group.Count);
        foreach (var prepared in group)
        {
            _writes.Add(prepared.Write, prepared.Write.TakeOrigin());
        }
    }

    // After the lock, the first moment: gives each caller its one answer. A caller made here can release its locks as soon
    // as it has it, so observe is given what those locks wait for before that; a forwarded write stays registered with
    // its connection, which does the same.
    public void Tell(Exception? answer, Action<Task> observe)
    {
        foreach (var (write, origin) in _writes)
        {
            BeforeRefusal?.Invoke();
            var failure = NotConfirmingFailure.OfSentWrite(answer);
            failure.OperationId = write.OperationId;
            if (origin is not null)
            {
                origin.Tell(failure);
            }
            else
            {
                BeforeLocks?.Invoke();
                observe(_settled.Task);
                _batchInputs += write.Keys?.Charge?.TakeAll() ?? 0;
                write.CompleteCall(failure);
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
        foreach (var (write, origin) in _writes)
        {
            write.Registration.Unregister();
            write.LetGoOfInputs();
            origin?.ReleaseInput();
            write.LeaveBarrier();
        }

        _settled.SetResult();
    }
}
