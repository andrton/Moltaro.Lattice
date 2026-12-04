using Moltaro.Lattice.Measurements.Node.Runs;

namespace Moltaro.Lattice.Engine.Tests.Gate.Node;

// The managed heap of a side is read when it has settled: one forced collection is not a fixed point,
// since objects of the runtime may survive one collection and not the next, so the collections repeat
// until two readings in a row agree, within a bound, and a heap that never settles fails the run rather
// than give a reading of no fixed point. Synthetic readings; nothing is collected here.
public sealed class ManagedHeapTests
{
    [Fact]
    public void The_reading_is_taken_when_two_collections_in_a_row_agree()
    {
        var collections = 0;
        long[] readings = [1_020_000, 1_000_000, 1_000_000, 990_000];

        var settled = ManagedHeap.Settled(() => readings[collections++], mostCollections: 4);

        Assert.Equal(1_000_000, settled);
        Assert.Equal(3, collections);
    }

    [Fact]
    public void A_heap_that_does_not_settle_within_the_bound_fails()
    {
        var collections = 0;
        long[] readings = [1_040_000, 1_030_000, 1_020_000, 1_010_000];

        Assert.Throws<InvalidOperationException>(() => ManagedHeap.Settled(() => readings[collections++], mostCollections: 4));
        Assert.Equal(4, collections);
    }
}
