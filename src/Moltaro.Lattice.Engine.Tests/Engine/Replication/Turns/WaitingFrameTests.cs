using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// The frame Waiting (Replication.FrameKindEnum.Waiting): sent at each freed turn to every child that still
// waits, and only then. It is empty, with no flags and the correlation id 0, in protocol version 8, and
// comes only before HelloReply; a child refuses any other at once with Unavailable. A child sends nothing
// before its turn: any frame from a waiting child ends its connection and its place.
public sealed class WaitingFrameTests
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Each_freed_turn_sends_Waiting_to_every_child_still_waiting_and_none_to_the_child_granted_the_turn()
    {
        var time = new ControlledTime();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { DeliveryTime = time }, OpenTimeout);
        await Pieces.InsertBeyondALinkAsync(master);
        await using var holder = TurnChild.Start(master, new EngineTestInputs { Time = new StillTime() });
        await holder.LoadingAsync();
        await using var first = TurnChild.Start(master, new EngineTestInputs { Time = new StillTime() });
        await TurnMaster.WaitingAsync(master, 1);
        await using var second = TurnChild.Start(master, new EngineTestInputs { Time = new StillTime() });
        await TurnMaster.WaitingAsync(master, 2);
        await using var third = TurnChild.Start(master, new EngineTestInputs { Time = new StillTime() });
        await TurnMaster.WaitingAsync(master, 3);

        // No turn frees: nothing is sent, however long they wait short of the OpenTimeout of the master.
        await time.AdvanceOnceArmedAsync(OpenTimeout, OpenTimeout - Tick, timers: 3);
        Assert.Equal(3, master.LoadTurns!.Waiting);
        Assert.All(new[] { first, second, third }, child => Assert.Empty(child.FromMaster));

        await holder.ReleaseAsync();
        await first.LoadingAsync();
        await Eventually.HoldsAsync(() => second.WaitingFrames == 1 && third.WaitingFrames == 1,
            "A freed turn did not send Waiting to every child still waiting.");

        await first.ReleaseAsync();
        await second.LoadingAsync();
        await Eventually.HoldsAsync(() => third.WaitingFrames == 2, "A freed turn did not send Waiting to the child still waiting.");

        await second.ReleaseAsync();
        await third.ReleaseAsync();

        Assert.Equal(0, first.WaitingFrames);
        Assert.Equal(1, second.WaitingFrames);
        Assert.Equal(2, third.WaitingFrames);
        Assert.All(new[] { second, third }, ExpectEmptyWaitingFramesBeforeHelloReply);
        Pieces.ExpectSameAt(master, third.Child);
    }

    // A relay puts an empty Waiting frame before the HelloReply of a master with a free turn, and numbers
    // every later frame one further.
    [Fact]
    public async Task A_child_accepts_an_empty_Waiting_frame_before_HelloReply_and_opens()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        ulong inserted = 0;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind == FrameKindEnum.HelloReply)
            {
                inserted = 1;
                return [Waiting(frame.StreamSequence, flags: 0, correlationId: 0, payload: []), frame.WithStreamSequence(frame.StreamSequence + 1)];
            }

            return [inserted == 0 ? frame : frame.WithStreamSequence(frame.StreamSequence + inserted)];
        });

        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);

        Pieces.ExpectSameAt(master, child);
    }

    // A Waiting frame that is not empty, or that comes after HelloReply, is put in the stream of a master
    // with a free turn by a relay, before or after its HelloReply, and every later frame is numbered one
    // further; the child refuses it, fails its open at once with Unavailable, long before its OpenTimeout,
    // and holds nothing.
    [Theory]
    [InlineData("a payload")]
    [InlineData("a flag")]
    [InlineData("a correlation id")]
    [InlineData("after HelloReply")]
    public async Task A_Waiting_frame_that_is_not_empty_or_comes_after_HelloReply_fails_the_open_at_once_with_Unavailable(string damage)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        ulong inserted = 0;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != FrameKindEnum.HelloReply)
            {
                return [inserted == 0 ? frame : frame.WithStreamSequence(frame.StreamSequence + inserted)];
            }

            var sequence = frame.StreamSequence;
            inserted = 1;

            return damage switch
            {
                "a payload" => [Waiting(sequence, flags: 0, correlationId: 0, payload: [0]), frame.WithStreamSequence(sequence + 1)],
                "a flag" => [Waiting(sequence, flags: Protocol.EndsABody, correlationId: 0, payload: []), frame.WithStreamSequence(sequence + 1)],
                "a correlation id" => [Waiting(sequence, flags: 0, correlationId: 1, payload: []), frame.WithStreamSequence(sequence + 1)],
                "after HelloReply" => [frame, Waiting(sequence + 1, flags: 0, correlationId: 0, payload: [])],
                _ => throw new ArgumentOutOfRangeException(nameof(damage), damage, "No such damage."),
            };
        });
        var allocator = new CountingNativeAllocator();
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound),
            new EngineTestInputs { Allocator = allocator });

        var failure = await Assert.ThrowsAsync<LatticeException>(() => child.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        allocator.ExpectEverythingReturned();
        await NothingRegistered.ExpectAsync(master, 100);
    }

    [Fact]
    public async Task Any_frame_from_a_waiting_child_ends_its_connection_and_its_place_in_the_line()
    {
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { BeforeMasterSend = replies.WaitAsync });
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await Handshake.RecordSettledAsync(master);
        replies.Hold();
        using var holder = await Peer.ConnectAsync(master.ListenUri!);
        await holder.SendAsync(handshake.Hello);
        await replies.EnteredAsync(1);
        using var waiter = await Peer.ConnectAsync(master.ListenUri!);
        await waiter.SendAsync(handshake.Hello);
        await TurnMaster.WaitingAsync(master, 1);

        await waiter.SendAppliedAsync(0);

        Assert.Empty(await waiter.ReceiveUntilTheEndAsync());
        await TurnMaster.WaitingAsync(master, 0);

        replies.Dispose();
        await holder.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0 && master.LoadTurns!.Held == 0,
            "The master holds a turn or a capture after the only child left to load has loaded.");
        Assert.Equal(1, TurnMaster.Cursors(master));
    }

    private static WireFrame Waiting(ulong sequence, uint flags, ulong correlationId, byte[] payload) =>
        WireFrame.Make(FrameKindEnum.Waiting, flags, correlationId, sequence, payload);

    // Every frame the child was sent before its HelloReply is an empty Waiting in protocol version 8, and
    // none comes after it.
    private static void ExpectEmptyWaitingFramesBeforeHelloReply(TurnChild child)
    {
        var frames = child.FromMaster.ToList();
        var reply = frames.FindIndex(frame => frame.Kind == FrameKindEnum.HelloReply);

        Assert.True(reply > 0, "The child was not sent HelloReply after a Waiting frame.");
        Assert.All(frames.Take(reply), frame =>
        {
            Assert.Equal(FrameKindEnum.Waiting, frame.Kind);
            Assert.Equal(8, frame.ProtocolVersion);
            Assert.Equal(0u, frame.Flags);
            Assert.Equal(0ul, frame.CorrelationId);
            Assert.Empty(frame.Payload);
        });
        Assert.DoesNotContain(frames.Skip(reply), frame => frame.Kind == FrameKindEnum.Waiting);
    }
}
