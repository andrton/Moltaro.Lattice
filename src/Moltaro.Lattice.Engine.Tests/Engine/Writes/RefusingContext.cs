namespace Moltaro.Lattice.Engine.Tests.Engine.Writes;

// A caller's dispatcher can report failure even after accepting work. The test runs
// any queued callback only after close, when there can be no more posts.
internal sealed class RefusingContext(bool enqueue) : SynchronizationContext
{
    private Action? _queued;

    public int Posts { get; private set; }

    public override void Post(SendOrPostCallback d, object? state)
    {
        Posts++;
        if (enqueue)
        {
            _queued = () => d(state);
        }

        throw new InvalidOperationException("The dispatcher is shutting down.");
    }

    public void Run(Action action)
    {
        var previous = Current;
        try
        {
            SetSynchronizationContext(this);
            action();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }

    public void Drain()
    {
        if (_queued is { } callback)
        {
            Run(callback);
        }
    }
}
