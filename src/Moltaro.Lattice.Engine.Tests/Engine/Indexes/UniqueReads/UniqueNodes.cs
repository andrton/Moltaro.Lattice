using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// A master, or a master and its child, whose node Reader reads by the key of one unique index. The child is opened while both
// are empty, so that it applies every write as a change: it has the tree of the master, and its entities take their root
// entries in the order of the writes.
internal abstract class UniqueNodes(EngineDatabase master, EngineDatabase? child) : IAsyncDisposable
{
    public static readonly string[] Names = ["master", "child"];

    public EngineDatabase Master => master;

    public EngineDatabase? Child => child;

    // The node that reads.
    public EngineDatabase Reader => child ?? master;

    // One batch. The tree returned is that of the node that reads, read under the lock of the writes, so that the whole
    // publication is over there, the removal of its old entries included.
    public async Task<IndexTree<long>> WriteAsync(Action<ILatticeWriteBatch> members)
    {
        using var batch = master.CreateWriteBatch();
        members(batch);
        await batch.CommitAsync();
        await Reader.WaitForPositionAsync(master.Position, Bound);

        return TreeOf(Reader);
    }

    // The same for the switch of a read, whose thread waits here inside the protection of reads.
    public IndexTree<long> WriteMeanwhile(Action<ILatticeWriteBatch> members) =>
        OwnThread.Run(() => WriteAsync(members)).WaitAsync(Bound).GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (child is not null)
        {
            await child.DisposeAsync();
        }

        await master.DisposeAsync();
    }

    // The nodes one of Names asks for.
    protected static async Task<(EngineDatabase Master, EngineDatabase? Child)> OpenNodesAsync(string node, LatticeSchema schema)
    {
        var master = await ReplicationNodes.OpenMasterAsync(schema);

        try
        {
            return (master, node == "child" ? await ReplicationNodes.OpenChildAsync(master.ListenUri!) : null);
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    // The tree of the index on the node given.
    protected abstract IndexTree<long> TreeOf(EngineDatabase node);
}
