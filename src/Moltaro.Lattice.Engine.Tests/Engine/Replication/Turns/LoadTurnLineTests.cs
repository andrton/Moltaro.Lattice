using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// A listening master loads at most ConcurrentChildLoadLimit children at once and gives the turns in the
// order it accepted the children (the remarks of LatticeDatabaseOptions.ConcurrentChildLoadLimit). Until
// its turn a child gets no HelloReply, has no cursor of the delivery tail and adds nothing to the charge
// of the budget: what its connection holds is at most one frame of the handshake per array. Its turn comes
// when the capture of a child before it ends. Each child loads through a link that holds its load in the
// middle (TurnChild), so that a turn frees only when the test lets a load go on.
public sealed class LoadTurnLineTests
{
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task A_child_beyond_the_limit_gets_no_HelloReply_holds_no_cursor_and_no_charge_and_loads_once_the_capture_before_it_ends()
    {
        await using var master = await TurnMaster.OpenAsync(limit: 1);
        await Pieces.InsertBeyondALinkAsync(master);
        await using var first = TurnChild.Start(master);
        await first.LoadingAsync();
        var loading = master.InspectHeld();

        await using var second = TurnChild.Start(master);
        await TurnMaster.WaitingAsync(master, 1);
        var waiting = master.InspectHeld();

        Assert.False(second.Replied);
        Assert.Equal(LatticeDatabaseStateEnum.Connecting, second.Child.State);
        Assert.Equal(1, master.Counters.ActiveCaptures);
        Assert.Equal(1, TurnMaster.Cursors(master));
        Assert.Equal(1, master.LoadTurns!.Held);
        Assert.Equal(loading.Charged, waiting.Charged);
        Assert.All(HeldInventory.Added(waiting.Arrays, loading.Arrays),
            array => Assert.InRange(array.Length, 0, TurnMaster.HandshakeFrame));

        await first.ReleaseAsync();
        await second.ReleaseAsync();

        Pieces.ExpectSameAt(master, second.Child);
        Assert.Equal(0, second.WaitingFrames);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0 && master.LoadTurns!.Held == 0,
            "The master still holds a turn or a capture of a child that has loaded.");
    }

    // Three children, one after another: under a limit of three none waits, under a limit of two the third
    // waits, and its turn comes at the first capture that ends, so it is sent no Waiting either.
    [Theory(Skip = TurnsAndSendDeadlines.NotImplemented)]
    [InlineData(3)]
    [InlineData(2)]
    public async Task Three_children_under_a_limit_of_three_load_at_once_and_under_a_limit_of_two_exactly_one_waits(int limit)
    {
        await using var master = await TurnMaster.OpenAsync(limit);
        await Pieces.InsertBeyondALinkAsync(master);
        await using var first = TurnChild.Start(master);
        await first.LoadingAsync();
        await using var second = TurnChild.Start(master);
        await second.LoadingAsync();
        await using var third = TurnChild.Start(master);

        if (limit == 3)
        {
            await third.LoadingAsync();
        }
        else
        {
            await TurnMaster.WaitingAsync(master, 1);
        }

        var loads = Math.Min(limit, 3);
        Assert.Equal(3 - loads, master.LoadTurns!.Waiting);
        Assert.Equal(loads, master.LoadTurns!.Held);
        Assert.Equal(loads, master.Counters.ActiveCaptures);
        Assert.Equal(limit == 3, third.Replied);

        await first.ReleaseAsync();
        await second.ReleaseAsync();
        await third.ReleaseAsync();

        Assert.All(new[] { first, second, third }, child => Assert.Equal(0, child.WaitingFrames));
        Pieces.ExpectSameAt(master, third.Child);
    }

    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task Children_waiting_behind_a_limit_of_one_load_in_the_order_the_master_accepted_them()
    {
        await using var master = await TurnMaster.OpenAsync(limit: 1);
        await Pieces.InsertBeyondALinkAsync(master);
        await using var holder = TurnChild.Start(master);
        await holder.LoadingAsync();
        await using var first = TurnChild.Start(master);
        await TurnMaster.WaitingAsync(master, 1);
        await using var second = TurnChild.Start(master);
        await TurnMaster.WaitingAsync(master, 2);
        await using var third = TurnChild.Start(master);
        await TurnMaster.WaitingAsync(master, 3);

        await holder.ReleaseAsync();
        await first.LoadingAsync();
        Assert.False(second.Replied);
        Assert.False(third.Replied);

        await first.ReleaseAsync();
        await second.LoadingAsync();
        Assert.False(third.Replied);

        await second.ReleaseAsync();
        await third.ReleaseAsync();
        Pieces.ExpectSameAt(master, third.Child);
    }

    // Four children started together under a limit of two: two load and two wait while the links hold,
    // and once the links let everything through no more than two captures are ever registered at once.
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task No_more_captures_than_the_limit_are_registered_at_once()
    {
        await using var master = await TurnMaster.OpenAsync(limit: 2);
        await Pieces.InsertBeyondALinkAsync(master);
        var children = Enumerable.Range(0, 4).Select(_ => TurnChild.Start(master)).ToList();

        try
        {
            await TurnMaster.WaitingAsync(master, 2);
            await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 2, "Two children do not load while the links hold.");

            var opened = Task.WhenAll(children.Select(child => child.ReleaseAsync()));
            var most = 0;
            while (!opened.IsCompleted)
            {
                most = Math.Max(most, master.Counters.ActiveCaptures);
                await Task.Delay(1);
            }

            await opened.WaitAsync(Bound);
            Assert.InRange(most, 0, 2);
            Assert.All(children, child => Pieces.ExpectSameAt(master, child.Child));
        }
        finally
        {
            foreach (var child in children)
            {
                await child.DisposeAsync();
            }
        }
    }
}
