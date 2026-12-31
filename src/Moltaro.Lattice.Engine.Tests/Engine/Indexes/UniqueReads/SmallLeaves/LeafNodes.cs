using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// A master of LeafSchema, or a master and its child, whose node Reader reads. The child is opened while both are empty, so
// that it applies every write as a change and has the tree of the master.
internal sealed class LeafNodes : IAsyncDisposable
{
    public static readonly string[] Names = ["master", "child"];

    private LeafNodes(EngineDatabase master, EngineDatabase? child)
    {
        Master = master;
        Child = child;
    }

    public EngineDatabase Master { get; }

    public EngineDatabase? Child { get; }

    public EngineDatabase Reader => Child ?? Master;

    public static async Task<LeafNodes> OpenAsync(string node)
    {
        var master = await ReplicationNodes.OpenMasterAsync(LeafSchema.Schema);

        try
        {
            return new LeafNodes(master, node == "child" ? await ReplicationNodes.OpenChildAsync(master.ListenUri!) : null);
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    // One batch. The tree returned is that of the node that reads, read under the lock of the writes, so that the whole
    // publication is over there, the removal of its old entries included.
    public async Task<IndexTree<long>> WriteAsync(Action<ILatticeWriteBatch> members)
    {
        using var batch = Master.CreateWriteBatch();
        members(batch);
        await batch.CommitAsync();
        await Reader.WaitForPositionAsync(Master.Position, Bound);

        return LeafSchema.TreeOf(Reader);
    }

    // The same for the switch of a read, whose thread waits here inside the protection of reads.
    public IndexTree<long> WriteMeanwhile(Action<ILatticeWriteBatch> members) =>
        OwnThread.Run(() => WriteAsync(members)).WaitAsync(Bound).GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (Child is not null)
        {
            await Child.DisposeAsync();
        }

        await Master.DisposeAsync();
    }
}
