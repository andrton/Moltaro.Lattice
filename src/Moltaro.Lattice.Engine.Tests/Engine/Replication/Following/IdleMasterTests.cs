using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// OpenTimeout bounds the waits of an open, not the life of a connection (the documentation of
// LatticeDatabaseOptions.OpenTimeout): how long a child waits for its master while it opens, and how long a
// master gives a connecting node to introduce itself. A master that writes nothing and a child that has
// nothing to acknowledge are idle, not gone: a Ready child whose master writes nothing for half as long
// again as the OpenTimeout of both keeps its connection and applies the next write when it comes. The test
// waits on purpose for longer than the timeout: no event marks a connection that was wrongly ended, and the
// behavior is about time.
public sealed class IdleMasterTests
{
    // Long enough for the open of a small database on a loaded machine (ReplicationNodes.ShortOpenTimeout):
    // a timeout of 200 ms ended the open itself when two runs of the tests shared the machine.
    private static readonly TimeSpan OpenTimeout = ReplicationNodes.ShortOpenTimeout;

    [Fact]
    public async Task Child_whose_master_writes_nothing_for_longer_than_the_OpenTimeout_of_both_keeps_following()
    {
        var masterOptions = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            OpenTimeout = OpenTimeout,
        };
        await using var master = (EngineDatabase)LatticeDatabase.Create(masterOptions);
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        await Pieces.InsertAsync(master, 1, 1, dataBytes: 16);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildOptions(master.ListenUri!, OpenTimeout), new EngineTestInputs());

        await Task.Delay(1.5 * OpenTimeout);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, name: 8));

        await Eventually.AtAsync(child, written.Position);
        Pieces.ExpectSameAt(master, child);
    }
}
