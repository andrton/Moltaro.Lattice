using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;

// The nodes of the tests of a failover. A master leads a store, or the copy of it that a standby holds
// (ControlledProvider.Copy), and listens for children. Its clock is the one given. It runs no checkpoint of its own, and takes the random half of its
// leadership from the test where the test has to tell two leaderships of one place in the order apart.
internal static class FailoverNodes
{
    // The most entries of a line (LatticePersistenceHead.Leaderships).
    public const int LongestLine = 1_000;

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);

    public static async Task<EngineDatabase> OpenMasterAsync(ControlledProvider store, uint? nonce = null, LatticeSchema? schema = null,
        TimeProvider? time = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = store,
            Schema = schema ?? PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            OpenTimeout = Bound,
        }, new EngineTestInputs
        {
            Time = time,
            LeadershipNonce = nonce is { } given ? () => given : null,
            DisableBackgroundMaintenance = true,
        });

        await ReplicationNodes.OpenListeningAsync(master);
        return master;
    }

    // A child of the master whose waits for a position run on the clock given.
    public static Task<EngineDatabase> OpenChildAsync(EngineDatabase master, ControlledTime? waits = null) =>
        ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { PositionWaitTime = waits });

    // A closed store as the given number of masters leave it that led it one after another and each inserted one piece, the
    // first of them piece 1. One master inserts them all and saves the base, and the line then says who led when: opening
    // a thousand masters takes ten seconds. The result is the one the insert of piece 1 returned.
    public static async Task<(ControlledProvider Store, LatticeWriteResult First)> LedByAsync(int masters)
    {
        var store = new ControlledProvider();
        LatticeWriteResult first;
        await using (var master = await CheckpointMaster.OpenAsync(store, PieceSchema.Schema))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            first = await pieces.InsertAsync(PieceSchema.Of(1, 8));
            for (var number = 2; number <= masters; number++)
            {
                await pieces.InsertAsync(PieceSchema.Of(number, 8));
            }

            await master.CheckpointAsync();
        }

        var only = Assert.Single(store.Head.Leaderships.ToArray());
        var others = Enumerable.Range(2, masters - 1).Select(place => ProviderLeaderships.Entry(place, nonce: 0, start: (ulong)place - 1));
        store.Head = store.Head with { Leaderships = others.Prepend(only).TakeLast(LongestLine).ToArray() };

        return (store, first);
    }

    // The node knows that the leadership of the position ended before it, or that it knows no such leadership, and says so
    // at the call.
    public static void ExpectRefusedAtOnce(EngineDatabase node, LatticePosition position)
    {
        var waiting = node.WaitForPositionAsync(position, ReplicationNodes.BeyondTheBound).AsTask();

        Assert.False(waiting.IsCompletedSuccessfully, $"The node at {node.Position} took {position} for a position it has applied.");
        Assert.True(waiting.IsCompleted, $"The node at {node.Position} waits for {position}.");
        Assert.Equal(LatticeErrorEnum.HistoryMismatch, Assert.IsType<LatticeException>(waiting.Exception?.InnerException).Error);
    }

    // The node has applied the position: the wait for it ends at the call.
    public static void ExpectApplied(EngineDatabase node, LatticePosition position)
    {
        var waiting = node.WaitForPositionAsync(position, ReplicationNodes.BeyondTheBound).AsTask();

        Assert.True(waiting.IsCompletedSuccessfully, $"The node at {node.Position} did not take {position} for a position it has applied.");
    }

    // The child does not know the leadership of the position and cannot tell whether it will learn of it: the wait lasts
    // until its deadline on the clock of the child, also when the child applies something meanwhile.
    public static async Task ExpectDeadlineAsync(EngineDatabase child, ControlledTime waits, LatticePosition position, Func<Task>? meanwhile = null)
    {
        var waiting = child.WaitForPositionAsync(position, Deadline).AsTask();
        Assert.False(waiting.IsCompleted, $"The child at {child.Position} decided on {position}, whose leadership it does not know, at the call.");
        await Eventually.HoldsAsync(() => waits.HasTimerDueIn(Deadline), "The wait armed no timer for its deadline.");
        if (meanwhile is not null)
        {
            await meanwhile();
        }

        waits.Advance(Deadline);
        waits.DeliverDueTimers();

        var ended = await Assert.ThrowsAsync<LatticeException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, ended.Error);
    }
}
