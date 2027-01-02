namespace Moltaro.Lattice.Engine.Tests.Engine;

// A step of the engine, reached through a callback of EngineTestInputs, that fails once: at the call of the number given,
// counted from the moment the test names it. Every call before and after it passes.
internal sealed class FailingStep(string failure)
{
    private int _left;
    private bool _hasFailed;

    public bool HasFailed => Volatile.Read(ref _hasFailed);

    public void FailAt(int call) => Volatile.Write(ref _left, call);

    public void Reach()
    {
        if (Interlocked.Decrement(ref _left) == 0)
        {
            Volatile.Write(ref _hasFailed, true);
            throw new OutOfMemoryException(failure);
        }
    }
}
