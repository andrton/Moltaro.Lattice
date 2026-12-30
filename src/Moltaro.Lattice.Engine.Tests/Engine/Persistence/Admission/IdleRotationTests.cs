using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

// A durable master rotates its admission generation as its own work once a generation is due, whatever its
// LeadershipCheckInterval, so the generation an idle child holds is one the master still admits
// (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering"). The test owns the clocks of the
// operations, the leadership and the silence on both sides; the clock of the leadership never moves.
public sealed class IdleRotationTests
{
    // Longer than the default OperationRetention of 15 minutes.
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan SilenceTimeout = TimeSpan.FromMilliseconds(9);

    [Fact]
    public async Task An_idle_master_whose_leadership_check_is_longer_than_the_retention_admits_a_new_write_through_its_child()
    {
        var provider = new ControlledProvider();
        var operation = new ControlledTime();
        var sending = new ControlledTime();
        var receiving = new ControlledTime();
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            OpenTimeout = Bound,
            LeadershipCheckInterval = CheckInterval,
        }, new EngineTestInputs
        {
            OperationTime = operation,
            SilenceTime = sending,
            DisableBackgroundMaintenance = true,
        });
        await ListenFailure.ExplainAsync(master.OpenAsync().AsTask().WaitAsync(Bound));
        await DurableMaster.WatchingAsync(operation);
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        await using var child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri!,
            PeerSilenceTimeout = SilenceTimeout,
            SynchronizationTimeout = Bound,
        }, new EngineTestInputs { SilenceTime = receiving });
        await child.WaitForPositionAsync(first.Position, Bound).AsTask().WaitAsync(Bound);
        await AwaitReceiveAsync(receiving);
        await Eventually.HoldsAsync(() => sending.ArmedTimers == 1, "The connection never went idle.");

        // Two generations pass with no write and no check of the leadership. No generation has expired, so nothing
        // is retired and only a rotation commits.
        var previous = receiving.ArmCount;
        var commits = provider.StateCommits;
        operation.Advance(2 * WriteCoordinator.GenerationDuration);
        await Eventually.HoldsAsync(() =>
        {
            operation.DeliverDueTimers();
            return provider.StateCommits > commits;
        }, "The idle master did not rotate its generation.");

        // The rotation wakes the sender, whose clock stands still: the one frame the child can receive is the generation.
        await AwaitReceiveAsync(receiving, previous);

        var written = await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound);

        Assert.True(written.Changed);
        Assert.True(written.OperationId.Generation > first.OperationId.Generation);
    }
}
