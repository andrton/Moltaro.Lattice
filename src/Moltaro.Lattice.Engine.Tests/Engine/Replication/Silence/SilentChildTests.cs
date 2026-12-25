using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// What a master takes for the silence of a ready child and what it does not (docs/design/milestone-1-engine-contract.md,
// "A connection on the master", "Waiting"): only the time in which it waits for bytes counts, and every byte starts the
// wait again. What the end of a silent child does to its locks and its writes is in Locks.SilentChildLockTests.
public sealed class SilentChildTests
{
    // A child sends nothing from its Hello until it is ready. The peer has the whole load and sends its first frame late.
    [Fact]
    public async Task A_child_is_waited_for_from_its_first_frame_after_the_load_and_reset_a_timeout_after_its_last_one()
    {
        var silence = new ControlledTime();
        var sends = new ControlledTime();
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema), new EngineTestInputs { ChildSilenceTime = silence, SilenceTime = sends });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        await Eventually.HoldsAsync(() => sends.ArmedTimers == 1, "The master does not wait for something to send to the loaded child.");
        Assert.Equal(0, silence.ArmedTimers);

        silence.Advance(3 * SilenceTimeout);
        silence.DeliverDueTimers();
        await loaded.Peer.SendAppliedAsync(master.Position.Sequence);
        await MasterWaitsAsync(silence);

        PassAllButATick(silence, SilenceTimeout);
        PassTheLastTick(silence);

        await MasterServesAsync(master, children: 0);
        Assert.False(await loaded.Peer.EndedInOrderAsync(), "The master ended the silent child in order, not by a reset.");
    }

    // The frame takes almost four timeouts, and every part comes a tick before the one after the part before has passed.
    [Fact]
    public async Task A_frame_whose_parts_come_less_than_the_timeout_apart_is_taken_although_it_takes_longer_than_the_timeout()
    {
        var silence = new ControlledTime();
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        await loaded.Peer.SendAppliedAsync(master.Position.Sequence);
        await MasterWaitsAsync(silence);
        var frame = Assert.Single(loaded.RequestFrames(1, loaded.UpsertOfCode())).Bytes;
        int[] cuts = [0, 1, WireFrame.HeaderSize, frame.Length - 1, frame.Length];

        for (var part = 1; part < cuts.Length; part++)
        {
            PassAllButATick(silence, SilenceTimeout);
            await loaded.Peer.SendBytesAsync(frame.AsMemory(cuts[part - 1]..cuts[part]), completedFrames: part == cuts.Length - 1 ? 1 : 0);
            await MasterWaitsAsync(silence);
        }

        var reply = await loaded.ReceiveReplyAsync(1);
        Assert.Null(reply.Refusal);
        Assert.True(reply.Changed);
    }

    // The link holds a lock request of the child. It lets it go once the deadline has ended the receive and before the
    // master decides, and the master decides once the request waits in its socket.
    [Fact]
    public async Task Bytes_that_wait_in_the_system_when_the_timeout_ends_the_receive_are_read_first_and_the_child_keeps_its_connection()
    {
        var silence = new ControlledTime();
        Func<Socket, Task>? atDecision = null;
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs
        {
            ChildSilenceTime = silence,
            BeforeMasterReceiveDecision = async socket =>
            {
                if (Interlocked.Exchange(ref atDecision, null) is { } arrive)
                {
                    await arrive(socket);
                }
            },
        });
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(link.Address), new EngineTestInputs { ChildSilenceTime = new ControlledTime() });
        await MasterWaitsAsync(silence);
        await using var first = await child.Locks.AcquireExclusiveAsync("first").AsTask().WaitAsync(Bound);
        await MasterWaitsAsync(silence);
        link.Hold();
        var asking = child.Locks.AcquireExclusiveAsync("second", ReplicationNodes.BeyondTheBound).AsTask();
        await link.HeldAsync();
        Volatile.Write(ref atDecision, async socket =>
        {
            link.Release();
            await Eventually.HoldsAsync(() => socket.Available > 0, "The request does not wait in the socket of the master.");
        });

        silence.Advance(SilenceTimeout);
        silence.DeliverDueTimers();

        await BoundedWait.ForAsync(asking, "The request that waited in the system at the deadline of its child");
        await using var second = await asking;
        Assert.Null(Volatile.Read(ref atDecision));
        Assert.False(first.LockLostToken.IsCancellationRequested);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        await MasterWaitsAsync(silence);
    }

    // The request of the child waits for the memory of the master, which reads nothing of its child meanwhile. The other
    // clocks of the master stand still, so that only this one could end the wait, and the child, made by hand, sends
    // nothing after its request that would begin another.
    [Fact]
    public async Task A_pause_of_the_masters_own_reading_longer_than_the_timeout_costs_the_child_nothing_and_the_wait_after_it_is_a_whole_one()
    {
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

        using (LoadRoom.Leave(master, 0))
        {
            await loaded.SendRequestAsync(1, loaded.UpsertOfCode());
            await Eventually.HoldsAsync(() => master.Budget.HasWaiter, "The request did not come to wait for the memory of the master.");
            silence.Advance(3 * SilenceTimeout);
            silence.DeliverDueTimers();
        }

        var reply = await loaded.ReceiveReplyOrTheEndAsync(1);
        Assert.True(reply is not null, "The master ended the child for its own pause.");
        Assert.True(reply.Changed);
        await MasterWaitsAsync(silence);

        PassAllButATick(silence, SilenceTimeout);
        Assert.Equal(1, ConnectionProbe.Count(master));
        PassTheLastTick(silence);

        await MasterServesAsync(master, children: 0);
        Assert.False(await loaded.Peer.EndedInOrderAsync(), "The master ended the silent child in order, not by a reset.");
    }

    [Theory]
    [InlineData(LatticeRoleEnum.Master)]
    [InlineData(LatticeRoleEnum.Child)]
    public async Task Once_either_node_has_closed_no_timer_of_the_silence_lives_on_either_side(LatticeRoleEnum closes)
    {
        var silence = new ControlledTime();
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), new EngineTestInputs
        {
            ChildSilenceTime = signs.Time,
            BeforeChildSendAdmission = signs.Sending,
        });
        await PassAnIntervalAsync(silence, signs, relay);
        await signs.CountFromTheLastSendAsync();
        var following = child.FollowingTask!;

        await (closes == LatticeRoleEnum.Master ? master : child).CloseAsync().AsTask().WaitAsync(Bound);

        await following.WaitAsync(Bound);
        Assert.Equal(0, signs.Time.LiveTimers);
        await MasterServesAsync(master, children: 0);
        Assert.Equal(0, silence.LiveTimers);
    }

    // The heartbeat and the request after it reach the master together.
    [Fact]
    public async Task A_heartbeat_of_a_child_passes_between_two_whole_requests()
    {
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema), new EngineTestInputs { ChildSilenceTime = new ControlledTime() });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        await loaded.SendRequestAsync(1, loaded.UpsertOfCode());
        Assert.Null((await loaded.ReceiveReplyAsync(1)).Refusal);

        var sequence = loaded.Peer.NextStreamSequence;
        var request = Assert.Single(loaded.RequestFrames(2, loaded.UpsertOfCode(), firstSequence: sequence + 1));
        await loaded.Peer.SendBytesAsync((byte[])[.. MasterSilence.Heartbeat(sequence).Bytes, .. request.Bytes], completedFrames: 2);

        var reply = await loaded.ReceiveReplyOrTheEndAsync(2);
        Assert.True(reply is not null, "The master ended the connection at the heartbeat of its child.");
        Assert.Null(reply.Refusal);
    }

    // The master closes with the first of two frames read and drops the second, so the request never ends for it. The clock
    // moves a tick before each send, so that a wait begun at the present time shows that the master has read that frame.
    [Fact]
    public async Task A_heartbeat_after_a_request_that_the_close_of_the_master_cut_in_two_is_passed_over()
    {
        var silence = new ControlledTime();
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        await loaded.Peer.SendAppliedAsync(master.Position.Sequence);
        await MasterWaitsAsync(silence);
        var body = loaded.UpsertOfCode();
        var request = loaded.RequestFrames(1, body, framePayload: body.Length);
        Assert.Equal(2, request.Count);
        silence.Advance(Tick);
        await loaded.Peer.SendAsync(request[0]);
        await MasterWaitsAsync(silence);

        var closing = master.CloseAsync().AsTask();
        await loaded.Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Closed);
        silence.Advance(Tick);
        await loaded.Peer.SendAsync(request[1]);
        await MasterWaitsAsync(silence);
        silence.Advance(Tick);
        await loaded.Peer.SendAsync(MasterSilence.Heartbeat(loaded.Peer.NextStreamSequence));

        await MasterWaitsAsync(silence);
        Assert.False(closing.IsCompleted, "The master ended the connection before its child ended its side.");
        Assert.True(await loaded.Peer.EndedInOrderAsync(), "The master reset the connection at the heartbeat of its child.");
        loaded.Dispose();
        await closing.WaitAsync(Bound);
    }

    // A heartbeat carries nothing, and between the frames of a request it splits a message.
    [Theory]
    [InlineData("body")]
    [InlineData("flags")]
    [InlineData("correlation")]
    [InlineData("inside a request")]
    public async Task A_damaged_or_misplaced_heartbeat_of_a_child_ends_its_connection(string damage)
    {
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema), new EngineTestInputs { ChildSilenceTime = new ControlledTime() });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        if (damage == "inside a request")
        {
            await loaded.Peer.SendAsync(loaded.RequestFrames(1, loaded.UpsertOfCode(), framePayload: 8, firstPayload: ForwardPayload.FirstRequestPayload)[0]);
        }

        var heartbeat = MasterSilence.Heartbeat(loaded.Peer.NextStreamSequence);
        await loaded.Peer.SendAsync(damage switch
        {
            "body" => heartbeat.WithPayload([0]),
            "flags" => heartbeat.WithFlags(1),
            "correlation" => heartbeat.WithCorrelationId(1),
            _ => heartbeat,
        });

        await loaded.Peer.ReceiveUntilTheEndAsync();
        await MasterServesAsync(master, children: 0);
    }
}
