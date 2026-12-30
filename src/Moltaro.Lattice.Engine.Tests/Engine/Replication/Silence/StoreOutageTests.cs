using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// A durable master advances its admission generation as its own work, apart from the check of its leadership; delivery
// to a child and its load read only the generation confirmed last (docs/design/operation-retry-protocol.md). So a
// store away across a due rotation, longer than the child's PeerSilenceTimeout and shorter than
// PersistenceRecoveryTimeout, or refusing the advance as a full disk does, neither silences nor ends a child's
// connection. The test owns the clocks of the operations, the leadership and the silence on both sides, and
// moves each alone: the rotation is due and the store away before the silence passes.
public sealed class StoreOutageTests
{
    private static readonly TimeSpan SilenceTimeout = TimeSpan.FromMilliseconds(9);

    // The idle interval of the master for that timeout: a heartbeat every third of it.
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(3);

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_store_away_across_a_due_rotation_or_refusing_the_advance_leaves_the_master_Ready_and_its_child_connected_and_receiving_heartbeats(bool away)
    {
        var provider = new ControlledProvider();
        var operation = new ControlledTime();
        var leadership = new ControlledTime();
        var sending = new ControlledTime();
        var receiving = new ControlledTime();
        await using var master = await OpenMasterAsync(provider, operation, leadership, sending);
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = relay.Address,
            PeerSilenceTimeout = SilenceTimeout,
            SynchronizationTimeout = Bound,
        }, new EngineTestInputs { SilenceTime = receiving });
        await child.WaitForPositionAsync(first.Position, Bound).AsTask().WaitAsync(Bound);
        await AwaitReceiveAsync(receiving);
        await Eventually.HoldsAsync(() => sending.ArmedTimers == 1, "The connection never went idle.");

        // The store goes away or refuses the advance, and a rotation becomes due; the master's own work tries it.
        // A refused advance is shown by an attempt of the advance, not by a check of the leadership.
        var commits = provider.StateCommits;
        var confirmations = provider.Confirmations;
        Fail(provider, away);
        operation.Advance(WriteCoordinator.GenerationDuration);
        await leadership.AdvanceOnceArmedAsync(CheckInterval, CheckInterval);
        await Eventually.HoldsAsync(() =>
        {
            operation.DeliverDueTimers();
            leadership.DeliverDueTimers();
            var advanced = provider.StateCommits > commits;
            return away ? advanced || provider.Confirmations > confirmations : advanced;
        }, "The master did not try its store once the rotation was due.");

        // Five idle intervals, longer than the child's silence timeout: a heartbeat in each, and the child never
        // reaches its timeout.
        var heartbeats = relay.FromMaster.Count(frame => frame.Kind == FrameKindEnum.Heartbeat);
        for (var period = 1; period <= 5; period++)
        {
            var previous = receiving.ArmCount;
            sending.Advance(Period);
            receiving.Advance(Period);
            Assert.Equal(0, receiving.DeliverDueTimers());
            sending.DeliverDueTimers();
            await AwaitReceiveAsync(receiving, previous);
            await Eventually.HoldsAsync(() => sending.ArmedTimers == 1, "The master did not start its next idle wait.");
            Assert.Equal(heartbeats + period, relay.FromMaster.Count(frame => frame.Kind == FrameKindEnum.Heartbeat));
            Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        // The store is back: a write reaches the child on the same connection.
        provider.Committing = null;
        provider.Confirming = null;
        var inserting = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        await DurableMaster.DriveAsync(leadership, leadership.ArmCount - 1, inserting, CheckInterval);
        var second = await inserting.WaitAsync(Bound);
        await child.WaitForPositionAsync(second.Position, Bound).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        Assert.Single(relay.FromChild, frame => frame.Kind == FrameKindEnum.Hello);
    }

    // The load of a child ends with the generation the master confirmed last; it does not wait for the store.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_loads_from_a_master_whose_store_is_away_or_refuses_the_advance_across_a_due_rotation(bool away)
    {
        var provider = new ControlledProvider();
        var operation = new ControlledTime();
        await using var master = await OpenMasterAsync(provider, operation, new ControlledTime(), new ControlledTime());
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        Fail(provider, away);
        operation.Advance(WriteCoordinator.GenerationDuration);

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });

        Assert.Equal(first.Position, child.Position);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    private static async Task<EngineDatabase> OpenMasterAsync(ControlledProvider provider, ControlledTime operation,
        ControlledTime leadership, ControlledTime sending)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            OpenTimeout = Bound,
            PersistenceRecoveryTimeout = TimeSpan.FromMinutes(5),
            LeadershipCheckInterval = CheckInterval,
        }, new EngineTestInputs
        {
            OperationTime = operation,
            LeadershipTime = leadership,
            SilenceTime = sending,
            DisableBackgroundMaintenance = true,
        });

        await ListenFailure.ExplainAsync(master.OpenAsync().AsTask().WaitAsync(Bound));
        await DurableMaster.WatchingAsync(operation);
        await DurableMaster.WatchingAsync(leadership, waits: 1);
        return master;
    }

    // Away: the connection to the store ended and no new one can be made. Otherwise the store refuses every commit
    // outright, as a full disk does.
    private static void Fail(ControlledProvider provider, bool away)
    {
        provider.Committing = _ => throw (away
            ? new LatticeException(LatticeErrorEnum.LeadershipLost, "The connection to the store ended.")
            : new LatticeException(LatticeErrorEnum.Unavailable, "The disk of the store is full."));
        if (away)
        {
            provider.Confirming = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.");
        }
    }
}
