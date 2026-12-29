using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

public sealed class HeartbeatStreamTests
{
    [Fact]
    public async Task Idle_heartbeats_keep_a_child_connected_without_progress_or_extra_acknowledgements()
    {
        var sending = new ControlledTime();
        var receiving = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = sending });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = relay.Address,
            PeerSilenceTimeout = TimeSpan.FromMilliseconds(9),
        };
        await using var child = await ReplicationNodes.OpenChildAsync(options, new EngineTestInputs { SilenceTime = receiving });
        await AwaitReceiveAsync(receiving);
        await Eventually.HoldsAsync(() => sending.ArmedTimers == 1 && Acknowledged.By(relay).Length > 0, "The connection never went idle.");
        var original = child.Position;
        var sequence = relay.FromMaster[^1].StreamSequence;
        for (var period = 1; period <= 5; period++)
        {
            var previous = receiving.ArmCount;
            sending.Advance(TimeSpan.FromMilliseconds(3) - Tick);
            Assert.Equal(0, sending.DeliverDueTimers());
            sending.Advance(Tick);
            receiving.Advance(TimeSpan.FromMilliseconds(3));
            Assert.Equal(0, receiving.DeliverDueTimers());
            Assert.Equal(1, sending.DeliverDueTimers());
            await AwaitReceiveAsync(receiving, previous);
            await Eventually.HoldsAsync(() => sending.ArmedTimers == 1, "The master did not start its next idle wait.");
            var heartbeat = relay.FromMaster[^1];
            Assert.Equal(Heartbeat(++sequence).Bytes, heartbeat.Bytes);
            Assert.Equal(period, relay.FromMaster.Count(frame => frame.Kind == FrameKindEnum.Heartbeat));
            Assert.Equal(original, child.Position);
            Assert.Equal(original, master.Position);
            Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        }

        var write = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await Eventually.AtAsync(child, write.Position);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        Assert.Equal([original.Sequence, write.Position.Sequence], Acknowledged.By(relay));
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await child.FollowingTask!.WaitAsync(Bound);
        Assert.Equal(LatticeStatusReasonEnum.MasterClosed, child.GetLocalStatus().Reason);
        await Eventually.HoldsAsync(() => sending.LiveTimers == 0, "The master did not release its idle wait.");
        Assert.Equal(0, sending.LiveTimers);
        Assert.Equal(0, receiving.LiveTimers);
    }

    // A write holds the lock of the writes for as long as it executes, which for a large one on a busy machine
    // is longer than the silence a child allows. After one interval an idle child still receives its Heartbeat
    // (docs/design/milestone-1-engine-contract.md, "Heartbeats") while a write holds that lock: when a
    // generation of the operations begins meanwhile, and when another child's oldest change passes its
    // SlowPeerTimeout meanwhile.
    [Fact]
    public async Task An_idle_child_receives_its_heartbeat_while_a_write_on_the_master_spans_a_generation_boundary()
    {
        var sending = new ControlledTime();
        var operation = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = sending,
            OperationTime = operation,
        });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { SilenceTime = new ControlledTime() });
        await Eventually.HoldsAsync(() => sending.ArmedTimers == 1, "The connection never went idle.");

        await ExpectHeartbeatWhileAWriteHoldsTheLockAsync(master, relay, sending, connections: 1,
            whileHeld: () => operation.Advance(WriteCoordinator.GenerationDuration));
    }

    [Fact]
    public async Task An_idle_child_receives_its_heartbeat_while_a_write_on_the_master_spans_another_childs_deadline()
    {
        var slowPeerTimeout = TimeSpan.FromSeconds(30);
        var sending = new ControlledTime();
        var delivery = new ControlledTime();
        await using var master = await DeliveryMaster.OpenAsync(timeout: slowPeerTimeout, inputs: new EngineTestInputs
        {
            SilenceTime = sending,
            DeliveryTime = delivery,
            OperationTime = new ControlledTime(),
        });

        // The late child acknowledges nothing, so its change stays in the tail; the idle child loads after it.
        await using var late = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { SilenceTime = new ControlledTime() });
        using var suspended = late.SuspendApplying();
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var idle = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { SilenceTime = new ControlledTime() });
        await Eventually.HoldsAsync(() => sending.ArmedTimers == 2, "The connections never went idle.");
        await Acknowledged.FirstAsync(master);

        // The timer of the tail is not delivered: only the write that holds the lock could revoke the late claim.
        await ExpectHeartbeatWhileAWriteHoldsTheLockAsync(master, relay, sending, connections: 2,
            whileHeld: () => delivery.Advance(slowPeerTimeout));
    }

    // Holds a write on the lock of the writes from before the senders wake until a frame reaches the idle child.
    private static async Task ExpectHeartbeatWhileAWriteHoldsTheLockAsync(EngineDatabase master, FrameRelay relay,
        ControlledTime sending, int connections, Action whileHeld)
    {
        var sent = relay.FromMaster.Count;

        using var held = HeldPublication.Arm(master, PublicationPointEnum.BeforePosition);
        var writing = OwnThread.Run(() => OwnThread.Wait(master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8))));
        await held.ReachedAsync();
        await Eventually.HoldsAsync(() => sending.ArmedTimers == connections, "The connections did not wait idle while the write was held.");
        whileHeld();
        sending.Advance(DefaultInterval);

        // The senders run inside DeliverDueTimers: one that waits for the lock must not block the test thread.
        var waking = Task.Run(sending.DeliverDueTimers);

        await Eventually.HoldsAsync(() => relay.FromMaster.Count > sent, "The master sent its idle child nothing while a write held the lock of the writes.");
        Assert.Equal(FrameKindEnum.Heartbeat, relay.FromMaster[sent].Kind);
        Assert.False(held.HasContinued, "The master sent its idle child a frame only once the write that held the lock of the writes went on.");
        held.Release();
        await writing.WaitAsync(Bound);
        await waking.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_siblings_refusals_wake_the_sender_but_cannot_postpone_an_idle_heartbeat()
    {
        var sending = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = sending });
        var original = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var idle = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { SilenceTime = new ControlledTime() });
        await using var busy = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { SilenceTime = new ControlledTime() });
        await Eventually.HoldsAsync(() => sending.ArmedTimers == 2, "Both connections must be waiting for work.");

        // Dispatch no timer. Only the shared wake from the other child's reply
        // can reveal the elapsed period. Neither child publishes a transaction.
        for (var period = 1; period <= 3; period++)
        {
            for (var step = 1; step <= 4; step++)
            {
                var previous = sending.ArmCount;
                sending.Advance(DefaultInterval / 4);
                await ExpectFailureAsync(busy.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask(),
                    LatticeErrorEnum.DuplicateKey);
                await Eventually.HoldsAsync(() => sending.ArmCount >= previous + 2 && sending.ArmedTimers == 2,
                    "Both senders must finish handling the shared wake before advancing time.");
                if (step < 4)
                {
                    Assert.Equal(period - 1, relay.FromMaster.Count(frame => frame.Kind == FrameKindEnum.Heartbeat));
                }
            }

            await Eventually.HoldsAsync(() => relay.FromMaster.Count(frame => frame.Kind == FrameKindEnum.Heartbeat) == period,
                "The master's shared wake failed to deliver the idle child's heartbeat.");
        }

        Assert.Equal(original.Position, idle.Position);
        Assert.Equal(original.Position, busy.Position);
        Assert.Equal(original.Position, master.Position);
    }

    [Fact]
    public async Task A_transaction_resets_the_idle_interval_and_a_stalled_heartbeat_has_a_send_deadline()
    {
        var sending = new ControlledTime();
        var delivery = new ControlledTime();
        var held = new HeldMasterSend(FrameKindEnum.Heartbeat);
        await using var master = await DeliveryMaster.OpenAsync(timeout: Interval, inputs: new EngineTestInputs
        {
            SilenceTime = sending,
            DeliveryTime = delivery,
            BeforeMasterSend = held.WaitAsync,
        });

        // Behind a link the child stays without its master.
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs { SilenceTime = new ControlledTime() });
        using (held)
        {
            await Eventually.HoldsAsync(() => sending.ArmedTimers == 1, "The master did not start the idle interval.");
            sending.Advance(DefaultInterval - TimeSpan.FromSeconds(1));
            var previous = sending.ArmCount;
            var change = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
            await Eventually.AtAsync(child, change.Position);
            await ReplicationNodes.WaitForAcknowledgementAsync(master);
            await Eventually.HoldsAsync(() => sending.ArmCount > previous && sending.ArmedTimers == 1,
                "The master did not resume its idle wait.");
            sending.Advance(DefaultInterval - Tick);
            Assert.Equal(0, sending.DeliverDueTimers());
            sending.Advance(Tick);
            Assert.Equal(1, sending.DeliverDueTimers());
            await held.EnteredAsync();
            delivery.Advance(Interval);
            Assert.Equal(1, delivery.DeliverDueTimers());
            await held.CancelledAsync();
        }

        await child.FollowingTask!.WaitAsync(Bound);
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, child.GetLocalStatus().Connection);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(0, sending.LiveTimers);
        Assert.Equal(0, delivery.LiveTimers);
    }

    [Theory]
    [InlineData("body")]
    [InlineData("flags")]
    [InlineData("correlation")]
    [InlineData("checksum")]
    [InlineData("sequence")]
    [InlineData("transaction")]
    [InlineData("reply")]
    public async Task A_bad_or_misplaced_heartbeat_ends_the_link_without_confirming_a_write(string damage)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
        });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind == FrameKindEnum.Transaction)
            {
                return [];
            }

            if (frame.Kind != FrameKindEnum.WriteReply)
            {
                return [frame];
            }

            var sequence = frame.StreamSequence;
            var heartbeat = Heartbeat(sequence);
            return damage switch
            {
                "body" => [heartbeat.WithPayload([0])],
                "flags" => [heartbeat.WithFlags(1)],
                "correlation" => [heartbeat.WithCorrelationId(1)],
                "checksum" => [heartbeat.WithDamagedCheck()],
                "sequence" => [heartbeat.WithStreamSequence(sequence + 1)],
                "transaction" => [WireFrame.Make(FrameKindEnum.Transaction, 0, 0, sequence,
                    TransactionPayload.Make(1, 1, 2, [TransactionPayload.Unchanged])), Heartbeat(sequence + 1)],
                "reply" => [ForwardPayload.Frames(frame.Kind, frame.CorrelationId, sequence,
                    ForwardPayload.BodyOf([frame]), framePayload: 8)[0], Heartbeat(sequence + 1)],
                _ => throw new ArgumentOutOfRangeException(nameof(damage)),
            };
        });
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs
        {
            DeliveryTime = new ControlledTime(),
            SilenceTime = new ControlledTime(),
        });
        var original = child.Position;
        await ExpectFailureAsync(child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask(),
            LatticeErrorEnum.IndeterminateOutcome);
        await child.FollowingTask!.WaitAsync(Bound);
        Assert.Equal(original, child.Position);
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, child.GetLocalStatus().Connection);
        Assert.NotEqual(LatticeStatusReasonEnum.MasterTimeout, child.GetLocalStatus().Reason);
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
    }
}
