namespace Moltaro.Lattice.Engine.Tests.Engine;

// A step of the engine, reached through a callback of EngineTestInputs, that fails once each time the test says so: at the
// call of the number given, counted from that moment. Every other call passes. What the test does at the failure is done
// before it is thrown.
internal sealed class FailingStep(string failure, Action? failed = null)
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
            failed?.Invoke();
            throw new OutOfMemoryException(failure);
        }
    }
}
