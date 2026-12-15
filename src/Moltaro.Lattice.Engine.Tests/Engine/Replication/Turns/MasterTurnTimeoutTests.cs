using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// A master ends a connection that waits for a turn at its own OpenTimeout, counted on its clock of
// delivery from the later of the join and the last turn that freed; it ends it by reset, and holds nothing
// more for it. A waiter whose time is up when a turn frees, at that very instant included, is not given
// the turn. The holder of the turn is held before its HelloReply (HeldReplies) and the waiters are
// connections of the test (Peer). The master arms the wait of a connection on its clock when the
// connection joins the line; a test moves the clock only once it has, and a restart takes effect before
// the frame Waiting that announces it is sent.
public sealed class MasterTurnTimeoutTests
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task A_connection_waiting_one_tick_less_than_the_masters_OpenTimeout_still_waits_and_at_it_is_reset_holding_nothing()
    {
        var time = new ControlledTime();
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { DeliveryTime = time, BeforeMasterSend = replies.WaitAsync }, OpenTimeout);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await TurnMaster.RecordHandshakeAsync(master);
        replies.Hold();
        using var holder = await Peer.ConnectAsync(master.ListenUri!);
        await holder.SendAsync(handshake.Hello);
        await replies.EnteredAsync(1);
        var before = master.InspectHeld();

        using var waiter = await JoinAsync(master, time, handshake, waiting: 1);

        time.Advance(OpenTimeout - Tick);
        time.DeliverDueTimers();
        Assert.Equal(1, master.LoadTurns!.Waiting);

        time.Advance(Tick);
        time.DeliverDueTimers();

        Assert.False(await waiter.EndedInOrderAsync(), "The master ended the waiting connection in order instead of by reset.");
        await TurnMaster.WaitingAsync(master, 0);
        var after = master.InspectHeld();
        Assert.Equal(before.Charged, after.Charged);
        Assert.Empty(HeldInventory.Added(after.Arrays, before.Arrays));
        Assert.Equal(1, master.LoadTurns!.Held);

        replies.Dispose();
        await holder.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
    }

    // The holder ends its load one tick before the OpenTimeout of two waiters: the first gets the turn, and
    // the second, sent Waiting, waits a whole OpenTimeout again from that instant.
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task A_turn_freed_one_tick_before_the_masters_OpenTimeout_starts_the_wait_of_the_next_waiter_again()
    {
        var time = new ControlledTime();
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { DeliveryTime = time, BeforeMasterSend = replies.WaitAsync }, OpenTimeout);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await TurnMaster.RecordHandshakeAsync(master);
        replies.Hold();
        using var holder = await Peer.ConnectAsync(master.ListenUri!);
        await holder.SendAsync(handshake.Hello);
        await replies.EnteredAsync(1);
        using var first = await JoinAsync(master, time, handshake, waiting: 1);
        using var second = await JoinAsync(master, time, handshake, waiting: 2);

        time.Advance(OpenTimeout - Tick);
        time.DeliverDueTimers();
        replies.PassOne();
        await holder.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        await replies.EnteredAsync(2);
        Assert.Equal(FrameKindEnum.Waiting, Assert.Single(await second.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Waiting)).Kind);

        time.Advance(OpenTimeout - Tick);
        time.DeliverDueTimers();
        Assert.Equal(1, master.LoadTurns!.Waiting);

        time.Advance(Tick);
        time.DeliverDueTimers();

        Assert.False(await second.EndedInOrderAsync(), "The master ended the waiting connection in order instead of by reset.");
        await TurnMaster.WaitingAsync(master, 0);
        Assert.Equal(1, master.LoadTurns!.Held);

        replies.Dispose();
        await first.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
    }

    // The first waiter joins one tick before the second. The holder ends its load at the instant the
    // OpenTimeout of the first is up, before the master has delivered its timer: the first is not given the
    // turn and is ended, and the second gets it.
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task A_turn_freed_at_the_instant_a_waiter_expires_is_not_given_to_it_but_to_the_next()
    {
        var time = new ControlledTime();
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { DeliveryTime = time, BeforeMasterSend = replies.WaitAsync }, OpenTimeout);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await TurnMaster.RecordHandshakeAsync(master);
        replies.Hold();
        using var holder = await Peer.ConnectAsync(master.ListenUri!);
        await holder.SendAsync(handshake.Hello);
        await replies.EnteredAsync(1);
        using var expired = await JoinAsync(master, time, handshake, waiting: 1);
        time.Advance(Tick);
        using var next = await JoinAsync(master, time, handshake, waiting: 2);

        time.Advance(OpenTimeout - Tick);
        replies.Dispose();
        await holder.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        await next.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        time.DeliverDueTimers();

        Assert.Empty(await expired.ReceiveUntilTheEndAsync());
        await Eventually.HoldsAsync(() => master.LoadTurns!.Waiting == 0 && master.LoadTurns!.Held == 0,
            "The master still counts a turn or a place in the line after both waiters have left it.");
    }

    // A connection of the test sends the Hello and joins the line as the waiter of the number given; the
    // master has armed its wait on its clock of delivery when this returns.
    private static async Task<Peer> JoinAsync(EngineDatabase master, ControlledTime time, Handshake handshake, int waiting)
    {
        var arms = time.ArmCount;
        var peer = await Peer.ConnectAsync(master.ListenUri!);

        await peer.SendAsync(handshake.Hello);
        await Eventually.HoldsAsync(() => master.LoadTurns!.Waiting == waiting && time.ArmCount > arms,
            $"The connection did not join the line as waiter {waiting} with its wait armed.");
        return peer;
    }
}
