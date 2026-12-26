namespace Moltaro.Lattice.Engine.Child.Following;

// The holds of the tests on the application of a child (EngineDatabase.SuspendApplying), over every connection it makes. The
// lock guards the count and the task that the end of the last hold completes; it is taken alone.
internal sealed class Suspensions
{
    private readonly Lock _gate = new();

    private int _held;

    private TaskCompletionSource? _resumed;

    // Holds back the application of what the child receives until the suspension is disposed.
    public IDisposable Suspend()
    {
        lock (_gate)
        {
            if (_held++ == 0)
            {
                _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        return new Suspension(this);
    }

    // The end of one suspension: the application goes on once none is left.
    public void Resume()
    {
        TaskCompletionSource? resumed = null;

        lock (_gate)
        {
            if (--_held == 0)
            {
                resumed = _resumed;
                _resumed = null;
            }
        }

        resumed?.TrySetResult();
    }

    // Completed when no suspension is held, otherwise when the last one ends.
    public Task WhenNone()
    {
        lock (_gate)
        {
            return _resumed?.Task ?? Task.CompletedTask;
        }
    }
}
