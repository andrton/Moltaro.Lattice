using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// A child that leaves gives up its place: the master keeps a receive pending on a connection from its
// Hello on, so the reset or the end in order of a child that waits for a turn takes it out of the line at
// once, and the next child gets the turn when it frees; a child whose turn has come and that waits for the
// memory of its load frees its turn when it leaves. The children that leave are connections of the test
// (Peer) that send the Hello of a real child (Handshake), recorded before any turn is held.
public sealed class LeavingTheLineTests
{
    [Theory(Skip = TurnsAndSendDeadlines.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_waiting_child_that_resets_or_ends_in_order_leaves_the_line_and_the_next_child_gets_the_freed_turn(bool inOrder)
    {
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { BeforeMasterSend = replies.WaitAsync });
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await TurnMaster.RecordHandshakeAsync(master);
        replies.Hold();
        using var holder = await Peer.ConnectAsync(master.ListenUri!);
        await holder.SendAsync(handshake.Hello);
        await replies.EnteredAsync(1);

        using var leaving = await Peer.ConnectAsync(master.ListenUri!);
        await leaving.SendAsync(handshake.Hello);
        await TurnMaster.WaitingAsync(master, 1);
        await using var next = TurnChild.Start(master);
        await TurnMaster.WaitingAsync(master, 2);

        if (inOrder)
        {
            leaving.Dispose();
        }
        else
        {
            leaving.Reset();
        }

        await TurnMaster.WaitingAsync(master, 1);
        Assert.Equal(1, master.LoadTurns!.Held);

        replies.Dispose();
        await holder.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        await next.ReleaseAsync();

        Pieces.ExpectSameAt(master, next.Child);
        await Eventually.HoldsAsync(() => master.LoadTurns!.Held == 0 && master.LoadTurns!.Waiting == 0,
            "The master still counts a turn or a place in the line of a child that has left.");
    }

    [Theory(Skip = TurnsAndSendDeadlines.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_waiting_for_the_memory_of_its_load_that_leaves_frees_its_turn_for_the_next(bool inOrder)
    {
        var attempts = 0;
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            BeforeChildLoadReservation = _ => Interlocked.Increment(ref attempts),
            DisableBackgroundMaintenance = true,
        }, memoryLimit: 8L * InstanceBudget.Segment);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await TurnMaster.RecordHandshakeAsync(master);
        var recorded = Volatile.Read(ref attempts);
        using var leaving = await Peer.ConnectAsync(master.ListenUri!);
        using var room = HeldInventory.LeaveAbout(master, 0, out _);

        await leaving.SendAsync(handshake.Hello);
        await Eventually.HoldsAsync(() => Volatile.Read(ref attempts) == recorded + 1 && master.LoadTurns!.Held == 1,
            "The child whose turn came did not try to reserve the memory of its load.");
        await using var next = TurnChild.Start(master);
        await TurnMaster.WaitingAsync(master, 1);

        if (inOrder)
        {
            leaving.Dispose();
        }
        else
        {
            leaving.Reset();
        }

        // The turn passes to the next child, which tries to reserve its load in turn and waits as well.
        await Eventually.HoldsAsync(() => Volatile.Read(ref attempts) == recorded + 2 && master.LoadTurns!.Waiting == 0,
            "The turn of the child that left did not pass to the next.");
        Assert.Equal(1, master.LoadTurns!.Held);
        Assert.False(next.Replied);
        Assert.Equal(0, next.WaitingFrames);
        Assert.Equal(0, master.Counters.ActiveCaptures);

        // The memory released wakes the next child, which loads with the turn it was given.
        room.Dispose();
        await next.ReleaseAsync();
        Pieces.ExpectSameAt(master, next.Child);
    }
}
