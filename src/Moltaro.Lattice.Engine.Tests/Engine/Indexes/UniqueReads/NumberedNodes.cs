using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// The nodes of UniqueSchema whose reader reads Numbered.
internal sealed class NumberedNodes : UniqueNodes
{
    private NumberedNodes(EngineDatabase master, EngineDatabase? child)
        : base(master, child)
    {
    }

    public static async Task<NumberedNodes> OpenAsync(string node)
    {
        var (master, child) = await OpenNodesAsync(node, UniqueSchema.Schema);

        return new NumberedNodes(master, child);
    }

    // A master alone, opened with the inputs given.
    public static async Task<NumberedNodes> OpenAsync(EngineTestInputs inputs) =>
        new(await EngineMaster.OpenAsync(UniqueSchema.Schema, inputs), child: null);

    public static UniqueSchema.Numbered Of(long id, long number) => new() { Id = id, Number = number };

    // Entities 1 to 300, each with ten times its id, in several full leaves whose separators are copies of their first entries.
    public async Task<IndexTree<long>> FillAsync()
    {
        var tree = await WriteAsync(batch =>
        {
            for (var id = 1L; id <= 300; id++)
            {
                batch.Insert(Of(id, 10 * id));
            }
        });
        Assert.True(tree.Leaves.Count > 3, $"The tree has {tree.Leaves.Count} leaves.");
        Assert.Contains(tree.Leaves[1][0], tree.Separators);
        Assert.Contains(tree.Leaves[2][0], tree.Separators);

        return tree;
    }

    // The read on a thread of its own, which the switch may hold.
    public Task<long?> ReadAsync(string form, long number) =>
        OwnThread.Run(() => OwnerRead.Of(Reader, form, number)).WaitAsync(Bound);

    protected override IndexTree<long> TreeOf(EngineDatabase node) => IndexTree<long>.Of(node, "Numbered", "ByNumber");
}
