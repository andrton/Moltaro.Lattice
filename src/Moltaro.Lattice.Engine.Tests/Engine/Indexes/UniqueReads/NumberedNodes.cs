using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// A master of UniqueSchema, or a master and its child, whose node Reader reads Numbered. The child is opened while both are
// empty, so that it applies every write as a change and its entities take their root entries in the order of the writes.
internal sealed class NumberedNodes : IAsyncDisposable
{
    public static readonly string[] Names = ["master", "child"];

    private readonly EngineDatabase _master;

    private readonly EngineDatabase? _child;

    private NumberedNodes(EngineDatabase master, EngineDatabase? child)
    {
        _master = master;
        _child = child;
    }

    // The node that reads.
    public EngineDatabase Reader => _child ?? _master;

    public static async Task<NumberedNodes> OpenAsync(string node)
    {
        var master = await ReplicationNodes.OpenMasterAsync(UniqueSchema.Schema);

        try
        {
            return new NumberedNodes(master, node == "child" ? await ReplicationNodes.OpenChildAsync(master.ListenUri!) : null);
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    public static UniqueSchema.Numbered Of(long id, long number) => new() { Id = id, Number = number };

    // One batch. The tree returned is that of the node that reads, read under the lock of the writes, so that the whole
    // publication is over there, the removal of its old entries included.
    public async Task<IndexTree<long>> WriteAsync(Action<ILatticeWriteBatch> members)
    {
        using var batch = _master.CreateWriteBatch();
        members(batch);
        await batch.CommitAsync();
        await Reader.WaitForPositionAsync(_master.Position, Bound);

        return IndexTree<long>.Of(Reader, "Numbered", "ByNumber");
    }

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

    // The same as WriteAsync for the switch of a read, whose thread waits here inside the protection of reads.
    public IndexTree<long> WriteMeanwhile(Action<ILatticeWriteBatch> members) =>
        OwnThread.Run(() => WriteAsync(members)).WaitAsync(Bound).GetAwaiter().GetResult();

    // The read on a thread of its own, which the switch may hold.
    public Task<long?> ReadAsync(string form, long number) =>
        OwnThread.Run(() => OwnerRead.Of(Reader, form, number)).WaitAsync(Bound);

    public async ValueTask DisposeAsync()
    {
        if (_child is not null)
        {
            await _child.DisposeAsync();
        }

        await _master.DisposeAsync();
    }
}
