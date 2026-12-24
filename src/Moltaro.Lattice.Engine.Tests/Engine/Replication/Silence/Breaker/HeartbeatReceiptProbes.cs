using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// What a heartbeat of a child costs its master, and what it may follow (docs/design/milestone-1-engine-contract.md,
// "Heartbeats", "The close of the master"). The child is made by hand.
public sealed class HeartbeatReceiptProbes
{
    // Each heartbeat comes a tick before the timeout, and the wait that begins with it is a whole one.
    [Fact]
    public async Task A_master_takes_the_heartbeats_of_a_child_while_its_lock_of_the_writes_is_held()
    {
        var silence = new ControlledTime();
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema),
            new EngineTestInputs { ChildSilenceTime = silence, DisableBackgroundMaintenance = true });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        await loaded.Peer.SendAppliedAsync(master.Position.Sequence);
        await MasterWaitsAsync(silence);

        using (HeldWrites.Start(master.Parts!.Writes))
        {
            for (var beat = 0; beat < 3; beat++)
            {
                silence.Advance(SilenceTimeout - Tick);
                await SendHeartbeatAsync(loaded);
                await MasterWaitsAsync(silence);
            }
        }

        Assert.Equal(1, ConnectionProbe.Count(master));
    }

    // The grace of the close, on the clock of delivery, never passes.
    [Fact]
    public async Task A_master_that_closes_gives_up_a_child_that_falls_silent_after_Closed_at_the_timeout()
    {
        var silence = new ControlledTime();
        var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema),
            new EngineTestInputs { ChildSilenceTime = silence, DeliveryTime = new ControlledTime() });
        try
        {
            using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
            await loaded.Peer.SendAppliedAsync(master.Position.Sequence);
            await MasterWaitsAsync(silence);
            var closing = master.CloseAsync().AsTask();
            await loaded.Peer.ReceiveUntilAsync(frame => frame.Kind == ForwardPayload.Closed);

            silence.Advance(Interval);
            await SendHeartbeatAsync(loaded);
            await MasterWaitsAsync(silence);

            PassAllButATick(silence, SilenceTimeout);
            Assert.False(closing.IsCompleted);
            PassTheLastTick(silence);

            await BoundedWait.ForAsync(closing, "The close of the master with a silent child");
            Assert.Equal(0, silence.LiveTimers);
        }
        finally
        {
            await master.DisposeAsync();
        }
    }

    // More heartbeats than the buffer of the connection holds: a child with a short interval sends as many in a long pause.
    [Fact]
    public async Task A_child_that_sends_heartbeats_all_through_a_long_pause_of_its_master_keeps_its_connection_and_has_its_reply()
    {
        const int Beats = 20_000;
        var silence = new ControlledTime();
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema, memoryLimit: 16L * InstanceBudget.Segment), new EngineTestInputs
        {
            ChildSilenceTime = silence,
            OperationTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
            DisableBackgroundMaintenance = true,
        });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        await loaded.Peer.SendAppliedAsync(master.Position.Sequence);
        await MasterWaitsAsync(silence);
        Task beating;

        using (LoadRoom.Leave(master, 0))
        {
            await loaded.SendRequestAsync(1, loaded.UpsertOfCode());
            await Eventually.HoldsAsync(() => master.Budget.HasWaiter, "The request did not come to wait for the memory of the master.");
            var first = loaded.Peer.NextStreamSequence;
            var beats = Enumerable.Range(0, Beats).SelectMany(beat => MasterSilence.Heartbeat(first + (ulong)beat).Bytes).ToArray();
            beating = loaded.Peer.SendBytesAsync(beats, completedFrames: Beats);
            silence.Advance(3 * SilenceTimeout);
            silence.DeliverDueTimers();
        }

        var reply = await loaded.ReceiveReplyOrTheEndAsync(1);
        Assert.True(reply is not null, "The master ended the child that gave signs of life all through its pause.");
        Assert.True(reply.Changed);
        await beating.WaitAsync(Bound);
        silence.Advance(Interval);
        await SendHeartbeatAsync(loaded);
        await MasterWaitsAsync(silence);
    }

    private static Task SendHeartbeatAsync(LoadedPeer loaded) => loaded.Peer.SendAsync(MasterSilence.Heartbeat(loaded.Peer.NextStreamSequence));
}
