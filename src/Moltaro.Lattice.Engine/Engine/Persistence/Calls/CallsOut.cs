namespace Moltaro.Lattice.Engine.Persistence.Calls;

// How many calls of the checkpoints of one master the provider has not returned from. A call leaves the count before its
// checkpoint goes on, so between two checkpoints these are the calls that were given up. No lock.
internal sealed class CallsOut
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Enter() => Interlocked.Increment(ref _count);

    public void Leave() => Interlocked.Decrement(ref _count);
}
