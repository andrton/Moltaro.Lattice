namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// The nodes of LeafSchema.
internal sealed class LeafNodes : UniqueNodes
{
    private LeafNodes(EngineDatabase master, EngineDatabase? child)
        : base(master, child)
    {
    }

    public static async Task<LeafNodes> OpenAsync(string node)
    {
        var (master, child) = await OpenNodesAsync(node, LeafSchema.Schema);

        return new LeafNodes(master, child);
    }

    protected override IndexTree<long> TreeOf(EngineDatabase node) => LeafSchema.TreeOf(node);
}
