using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// A child that leaves gives up its place or its turn: the master keeps a receive pending from the Hello on,
// so a waiting child that resets or ends in order leaves the line at once, and a child whose turn has come
// frees it when it leaves while it waits for memory or when its load fails. The children that leave are
// connections of the test (Peer) with the Hello of a real child (Handshake), or children of the test
// (TurnChild).
public sealed class LeavingTheLineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_waiting_child_that_resets_or_ends_in_order_leaves_the_line_and_the_next_child_gets_the_freed_turn(bool inOrder)
    {
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { BeforeMasterSend = replies.WaitAsync });
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await Handshake.RecordSettledAsync(master);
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

    [Theory]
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
        var handshake = await Handshake.RecordSettledAsync(master);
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

    // The connection of the child that holds the turn is reset in the middle of its load (TurnChild.Cut).
    [Fact]
    public async Task A_load_that_fails_in_its_middle_frees_its_turn_and_the_next_child_loads()
    {
        await using var master = await TurnMaster.OpenAsync(limit: 1);
        await Pieces.InsertBeyondALinkAsync(master);
        await using var failing = TurnChild.Start(master);
        await failing.LoadingAsync();
        await using var next = TurnChild.Start(master);
        await TurnMaster.WaitingAsync(master, 1);

        failing.Cut();

        await next.LoadingAsync();
        await next.ReleaseAsync();
        Pieces.ExpectSameAt(master, next.Child);
        Assert.Equal(0, next.WaitingFrames);
        await Eventually.HoldsAsync(() => master.LoadTurns!.Held == 0 && master.Counters.ActiveCaptures == 0,
            "The master holds a turn or a capture after the only child left to load has loaded.");
        Assert.Equal(1, TurnMaster.Cursors(master));
    }

    // The turn of a load that fails in its middle frees only once its capture has ended and its buffers are
    // released: at the first thing the next child does with its turn, the attempt to reserve its load
    // (EngineTestInputs.BeforeChildLoadReservation), no capture is active and the charge is what it was before
    // the failing child came.
    [Fact]
    public async Task A_load_that_fails_has_ended_its_capture_and_released_its_buffers_before_the_next_child_is_granted_the_turn()
    {
        EngineDatabase? observed = null;
        var reservations = 0;
        var atGrant = new TaskCompletionSource<(int Captures, long Charged)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            BeforeChildLoadReservation = _ =>
            {
                if (Interlocked.Increment(ref reservations) == 2)
                {
                    atGrant.TrySetResult((observed!.Parts!.Delivery.ActiveCaptures, observed.Budget.Charged));
                }
            },
            DisableBackgroundMaintenance = true,
        });
        observed = master;
        await Pieces.InsertBeyondALinkAsync(master);
        var charged = master.Budget.Charged;
        await using var failing = TurnChild.Start(master);
        await failing.LoadingAsync();
        await using var next = TurnChild.Start(master);
        await TurnMaster.WaitingAsync(master, 1);

        failing.Cut();

        await BoundedWait.ForAsync(atGrant.Task, "The turn of the next child");
        var (captures, chargedAtGrant) = await atGrant.Task;
        Assert.Equal(0, captures);
        Assert.Equal(charged, chargedAtGrant);
        await next.ReleaseAsync();
        Pieces.ExpectSameAt(master, next.Child);
    }
}
