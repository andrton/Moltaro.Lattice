namespace Moltaro.Lattice.Engine.Protection;

// Counts operations that close must let finish before freeing the arena, including writes from
// admission to outcome, received changes, drains, counters, and maintenance. Each operation enters
// before touching the database parts, through one scope (Scope), and leaves when its owner disposes
// the scope. Once the barrier closes, it refuses every new entry and its task completes when the last
// counted operation leaves. Reads use ReadEpochs so that they do not all change a shared count.
//
// The count and the mark of the close are one word that every change makes atomically, so an
// operation is either counted before the close or refused after it. The close sets the mark only after
// Closed is in the lifecycle of the instance (Lifecycle.InstanceLifecycle): on a master at once, and
// on a child after the wake of the position waiters and the cancellation of the open, so that the
// changes of its master are applied until then; a maintenance attempt that enters meanwhile is refused
// by the lifecycle. So a refusal by the barrier is always Closed. The mark decides no outcome alone:
// an operation refused here ranks Closed against its own conditions (docs/design/milestone-1-engine-contract.md,
// "The lifecycle of an instance").
internal sealed class CloseBarrier
{
    // The sign bit marks the close; the bits below it count the operations in progress.
    private const int ClosedMark = int.MinValue;

    // The object an operation refused after the close is disposed of, for its message.
    private readonly object _owner;

    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // For the tests of the engine: completes when the close has stopped waiting for counted operations.
    internal Task Drained => _drained.Task;

    private int _word;

    // For the tests of the engine: how many counted operations are in progress.
    internal int Operations => Volatile.Read(ref _word) & int.MaxValue;

    public CloseBarrier(object owner)
    {
        _owner = owner;
    }

    // Enters an operation, or refuses it with ObjectDisposedException after the close. The scope leaves
    // the barrier when its owner disposes it.
    public Scope Enter()
    {
        if (!TryEnter())
        {
            ObjectDisposedException.ThrowIf(true, _owner);
        }

        return new Scope(this);
    }

    // Counts the operation if the barrier is open and gives the scope that leaves it. After the close the
    // scope is empty and its Dispose does nothing.
    public bool TryEnter(out Scope scope)
    {
        if (!TryEnter())
        {
            scope = default;

            return false;
        }

        scope = new Scope(this);

        return true;
    }

    // Counts the operation if the barrier is open. A refused operation undoes its increment, the only
    // exit that is not a scope's.
    private bool TryEnter()
    {
        if (Interlocked.Increment(ref _word) >= 0)
        {
            return true;
        }

        Exit();

        return false;
    }

    // Leaves the barrier for an operation that entered: only through its scope (Scope.Dispose) and the
    // undo of a refused entry.
    private void Exit()
    {
        if (Interlocked.Decrement(ref _word) == ClosedMark)
        {
            _drained.TrySetResult();
        }
    }

    // Lets no operation enter any more and returns a task that completes once no operation is in
    // progress: at once when none is, otherwise when the last one exits. An operation refused after
    // the close brings the word to the mark again, and completing the task a second time does
    // nothing.
    public Task Close()
    {
        // The word before the mark: 0 when no operation is in progress.
        if (Interlocked.Or(ref _word, ClosedMark) == 0)
        {
            _drained.TrySetResult();
        }

        return _drained.Task;
    }

    // One counted operation. Its owner moves it and never copies it, and only its owner disposes it:
    // a copy disposed as well would leave the barrier twice. The default scope counts nothing.
    internal readonly struct Scope : IDisposable
    {
        private readonly CloseBarrier? _barrier;

        public Scope(CloseBarrier barrier)
        {
            _barrier = barrier;
        }

        // Leaves the barrier.
        public void Dispose() => _barrier?.Exit();
    }
}
