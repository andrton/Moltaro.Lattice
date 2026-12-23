using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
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
    [Fact(Skip = Pending)]
    public async Task A_child_is_waited_for_from_its_first_frame_after_the_load_and_reset_a_timeout_after_its_last_one()
    {
        var silence = new ControlledTime();
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema), new EngineTestInputs { SilenceTime = silence });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        await Eventually.HoldsAsync(() => silence.ArmedTimers > 0, "The connection of the loaded child did not go idle.");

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
    [Fact(Skip = Pending)]
    public async Task A_frame_whose_parts_come_less_than_the_timeout_apart_is_taken_although_it_takes_longer_than_the_timeout()
    {
        var silence = new ControlledTime();
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema), new EngineTestInputs { SilenceTime = silence });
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
    [Fact(Skip = Pending)]
    public async Task Bytes_that_wait_in_the_system_when_the_timeout_ends_the_receive_are_read_first_and_the_child_keeps_its_connection()
    {
        var silence = new ControlledTime();
        Func<Socket, Task>? atDecision = null;
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs
        {
            SilenceTime = silence,
            BeforeMasterReceiveDecision = async socket =>
            {
                if (Interlocked.Exchange(ref atDecision, null) is { } arrive)
                {
                    await arrive(socket);
                }
            },
        });
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(link.Address), new EngineTestInputs { SilenceTime = new ControlledTime() });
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

    // The request of a write waits for the memory of the master, which reads nothing of its child meanwhile. The clock of
    // that wait stands still, so that only the clock of silence could end it.
    [Fact(Skip = Pending)]
    public async Task A_pause_of_the_masters_own_reading_longer_than_the_timeout_costs_the_child_nothing_and_the_wait_after_it_is_a_whole_one()
    {
        await using var nodes = await BreakerNodes.OpenAsync(masterSilenceTimeout: SilenceTimeout);
        var master = nodes.Master;
        await MasterWaitsAsync(nodes.Silence);
        Task<LatticeWriteResult> writing;

        using (LoadRoom.Leave(master, 0))
        {
            writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            await Eventually.HoldsAsync(() => writing.IsCompleted || (nodes.PieceAttempts.Count == 1 && master.Budget.HasWaiter),
                "The request did not come to wait for the memory of the master.");
            nodes.Silence.Advance(3 * SilenceTimeout);
            nodes.Silence.DeliverDueTimers();
            Assert.False(writing.IsCompleted, "The write ended while the master waited for memory.");
        }

        Assert.True((await writing.WaitAsync(Bound)).Changed);
        Assert.Equal(LatticeConnectionStateEnum.Connected, nodes.Child.GetLocalStatus().Connection);

        // The child confirms its write, the last frame it sends.
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        await MasterWaitsAsync(nodes.Silence);
        PassAllButATick(nodes.Silence, SilenceTimeout);
        Assert.Equal(LatticeConnectionStateEnum.Connected, nodes.Child.GetLocalStatus().Connection);
        PassTheLastTick(nodes.Silence);
        await MasterServesAsync(master, children: 0);
    }

    [Theory(Skip = Pending)]
    [InlineData(LatticeRoleEnum.Master)]
    [InlineData(LatticeRoleEnum.Child)]
    public async Task Once_either_node_has_closed_no_timer_of_the_silence_lives_on_either_side(LatticeRoleEnum closes)
    {
        var silence = new ControlledTime();
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { SilenceTime = silence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var before = silence.LiveTimers;
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), new EngineTestInputs { SilenceTime = time });
        await MasterWaitsAsync(silence);
        await PassAnIntervalAsync(silence, time, relay);
        await ChildIsIdleAsync(time, relay);
        var following = child.FollowingTask!;

        await (closes == LatticeRoleEnum.Master ? master : child).CloseAsync().AsTask().WaitAsync(Bound);

        await following.WaitAsync(Bound);
        Assert.Equal(0, time.LiveTimers);
        await MasterServesAsync(master, children: 0);
        Assert.Equal(before, silence.LiveTimers);
    }

    // The heartbeat and the request after it reach the master together.
    [Fact(Skip = Pending)]
    public async Task A_heartbeat_of_a_child_passes_between_two_whole_requests()
    {
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema), new EngineTestInputs { SilenceTime = new ControlledTime() });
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

    // A heartbeat carries nothing, and between the frames of a request it splits a message.
    [Theory]
    [InlineData("body")]
    [InlineData("flags")]
    [InlineData("correlation")]
    [InlineData("inside a request")]
    public async Task A_damaged_or_misplaced_heartbeat_of_a_child_ends_its_connection(string damage)
    {
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema), new EngineTestInputs { SilenceTime = new ControlledTime() });
        using var loaded = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        if (damage == "inside a request")
        {
            await loaded.Peer.SendAsync(loaded.RequestFrames(1, loaded.UpsertOfCode(), framePayload: 8)[0]);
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
