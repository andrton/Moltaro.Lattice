namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// The queue in which a master keeps the replies it owes cannot take the next one, once for each time the test says so
// (EngineTestInputs.BeforeReplyRecord).
internal sealed class FailingRecord(Action? failed = null)
{
    private bool _failing;

    public void FailNext() => Volatile.Write(ref _failing, true);

    public void BeforeRecord()
    {
        if (Volatile.Read(ref _failing))
        {
            Volatile.Write(ref _failing, false);
            failed?.Invoke();
            throw new OutOfMemoryException("The queue of the replies could not grow.");
        }
    }
}
