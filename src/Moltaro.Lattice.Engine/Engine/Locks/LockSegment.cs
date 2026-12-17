namespace Moltaro.Lattice.Engine.Locks;

// A hash collision shares arbitration work only. Full ordinal names still
// identify independent queues under this segment's gate.
internal sealed class LockSegment
{
    public Lock Gate { get; } = new();
    public Dictionary<string, LockQueue> Names { get; } = new(StringComparer.Ordinal);
}
