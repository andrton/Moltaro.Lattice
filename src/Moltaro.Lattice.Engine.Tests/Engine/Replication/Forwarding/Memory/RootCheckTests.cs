using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// The master checks the root of a forwarded write as a child checks a root of a load (Replication.Load.BlockImport),
// with the starts of the values of each descriptor of the root in an array. That array is sized at the turn of
// the connection to the largest count of descriptors of the schema, with the rest of the bytes of its load, so a
// check takes no memory afterwards and cannot be refused for it.
public sealed class RootCheckTests
{
    [Fact]
    public async Task A_root_check_on_the_master_takes_no_memory_after_the_turn()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        var largest = PieceSchema.Schema.EntityTypes.Max(entityType => RootLayout.Compile(entityType, PieceSchema.Schema).Structure.DescriptorCount);

        var ready = ExpectAtRest(nodes.Master, nodes.Allocator);
        var starts = Assert.Single(ready.Arrays, StartsOfTheImport);
        Assert.Equal(largest, starts.Length);

        var written = await nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8, note: 10, data: 10)).AsTask().WaitAsync(Bound);
        Assert.True(written.Changed);

        var checkedRoot = ExpectAtRest(nodes.Master, nodes.Allocator);
        Assert.DoesNotContain(Added(checkedRoot.Arrays, ready.Arrays), array => array.Owner == "BlockImport");
        Assert.Equal(starts, Assert.Single(checkedRoot.Arrays, StartsOfTheImport));
    }

    // The starts of the descriptors that the import of the connection uses when it checks a root.
    private static bool StartsOfTheImport(HeldArray array) => array.Owner == "BlockImport" && array.ElementType == typeof(long);
}
