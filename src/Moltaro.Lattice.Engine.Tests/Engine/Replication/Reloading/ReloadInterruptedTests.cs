using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A reload that is interrupted at any of its moments: the connection is lost, the master closes and another one takes its
// place, or the child itself is closed.
public sealed class ReloadInterruptedTests
{
    private static readonly TimeSpan Timeout = new LatticeDatabaseOptions().ReloadReadTimeout;

    // The old load is untouched, and stays so while no master can be reached.
    [Theory]
    [InlineData(ReloadMomentEnum.Asking)]
    [InlineData(ReloadMomentEnum.Answered)]
    public async Task A_child_that_loses_the_connection_before_the_first_frame_serves_what_it_has_until_a_later_load_begins(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);

        nodes.Link.Cut(refusing: true);
        held.Release();
        await nodes.Link.AttemptAsync(nodes.Link.Attempts + 2);
        await AwayAsync(nodes.Child, LatticeStatusReasonEnum.ReloadRequired);
        await new EntryReads(nodes.Child).ExpectRoundAsync(1);
        Assert.Empty(nodes.Steps);

        nodes.Link.Refusing = false;
        await nodes.ReloadedAsync();
        ExpectNothingNamed(nodes);
    }

    // Its old load has gone, and what came of the new one goes with the connection. The reads and the waits for a position
    // that began before go on until a later load is whole.
    [Theory]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Swept)]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp)]
    public async Task A_child_that_loses_the_connection_during_the_load_is_Connecting_for_that_cause_and_loads_from_the_beginning(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var child = nodes.Child;
        var applying = child.WaitForPositionAsync(Ahead(child.Position, 2), ReplicationNodes.BeyondTheBound).AsTask();
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);
        var reading = new EntryReads(child).Begin("get by class");
        await nodes.WaitingAsync([reading], Timeout);

        nodes.Link.Cut(refusing: true);
        held.Release();
        await nodes.UntilAsync(() => nodes.Says(LatticeDatabaseStateEnum.Connecting, LatticeConnectionStateEnum.Connecting, LatticeStatusReasonEnum.ConnectionLost),
            () => $"The child that lost its master during the load is {nodes.Describe()}.");
        await nodes.Link.AttemptAsync(nodes.Link.Attempts + 2);
        ReloadingNodes.ExpectWaiting([reading, applying]);
        await ErrorAsync(ReloadSchema.WriteNoteAsync(child, 1), LatticeErrorEnum.Unavailable);
        await ErrorAsync(child.Locks.AcquireExclusiveAsync(Team).AsTask(), LatticeErrorEnum.Unavailable);

        nodes.Link.Refusing = false;
        EntryReads.ExpectRound("get by class", 2, await reading.WaitAsync(Bound));
        await applying.WaitAsync(Bound);
        await nodes.ReloadedAsync();
        ExpectNothingNamed(nodes);
    }

    // The load needs nothing more of the master, so the child may become Ready with it and come back as after any loss.
    [Theory]
    [InlineData(ReloadMomentEnum.CaughtUp)]
    [InlineData(ReloadMomentEnum.Published)]
    public async Task A_child_that_loses_the_connection_when_the_load_is_whole_serves_the_new_data_and_follows_its_master_again(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);
        var reading = new EntryReads(nodes.Child).Begin("get by class");
        await nodes.WaitingAsync([reading], Timeout);

        nodes.Link.Cut(refusing: true);
        held.Release();
        await nodes.Link.AttemptAsync(nodes.Link.Attempts + 2);
        nodes.Link.Refusing = false;

        EntryReads.ExpectRound("get by class", 2, await reading.WaitAsync(Bound));
        await nodes.ReloadedAsync();
    }

    // What came of the first history is not mixed with the second, whose position is lower.
    [Theory]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp)]
    public async Task A_child_that_finds_a_master_of_another_history_after_a_loss_during_the_load_has_the_data_of_that_one_alone(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var child = nodes.Child;
        var applying = child.WaitForPositionAsync(Ahead(child.Position, 100), ReplicationNodes.BeyondTheBound).AsTask();
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);
        var reading = new EntryReads(child).Begin("enumerate by class");
        await nodes.WaitingAsync([reading], Timeout);
        var next = await nodes.OpenMasterAsync(round: 7);

        nodes.TakeOver(next, round: 7);
        held.Release();
        nodes.Link.Refusing = false;

        EntryReads.ExpectRound("enumerate by class", 7, await reading.WaitAsync(Bound));
        await ErrorAsync(applying, LatticeErrorEnum.HistoryMismatch);
        await nodes.ReloadedAsync();
        Assert.Equal(next.Position.History, child.Position.History);
    }

    // The master ends the connection in order. A load that was all sent may still become the data of the child before it
    // finds the next master.
    [Theory]
    [InlineData(ReloadMomentEnum.Asking)]
    [InlineData(ReloadMomentEnum.Answered)]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Swept)]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp)]
    [InlineData(ReloadMomentEnum.CaughtUp)]
    [InlineData(ReloadMomentEnum.Published)]
    public async Task A_child_whose_master_closes_at_any_moment_of_a_reload_ends_with_the_database_of_the_next_master(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var first = nodes.Master;
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);
        var reading = new EntryReads(nodes.Child).Begin("get by class");
        if ((ReloadMomentEnum)moment >= ReloadMomentEnum.Marked)
        {
            await nodes.WaitingAsync([reading], Timeout);
        }

        nodes.TakeOver(await nodes.OpenMasterAsync(round: 7), round: 7, cut: false);
        var closing = first.CloseAsync().AsTask();
        held.Release();
        await closing.WaitAsync(Bound);
        nodes.Link.Refusing = false;

        var round = EntryReads.OneRound("get by class", await reading.WaitAsync(Bound));
        Assert.Contains(round, (ReloadMomentEnum)moment >= ReloadMomentEnum.Marked ? [2L, 7L] : new[] { 1L });
        await nodes.ReloadedAsync();
    }

    // The close ends every wait of the reload and of those who wait for it, and gives back the memory of whichever load
    // there is. The link holds its frame until the child has closed: a close waits for nothing of the master.
    [Theory]
    [InlineData(ReloadMomentEnum.Asking)]
    [InlineData(ReloadMomentEnum.Answered)]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Swept)]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp)]
    [InlineData(ReloadMomentEnum.CaughtUp)]
    [InlineData(ReloadMomentEnum.Published)]
    public async Task A_child_closed_at_any_moment_of_a_reload_ends_every_wait_with_ObjectDisposedException_and_holds_nothing(int moment)
    {
        var memory = new CountingNativeAllocator();
        var setup = new ReloadSetup { Allocator = memory };
        await using var nodes = await ReloadingNodes.OpenAsync(setup);
        var child = nodes.Child;
        var reads = new EntryReads(child);
        var applying = child.WaitForPositionAsync(Ahead(child.Position, 100), ReplicationNodes.BeyondTheBound).AsTask();
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);
        Task<long[]>[] reading = (ReloadMomentEnum)moment >= ReloadMomentEnum.Marked ? [.. EntryReads.Kinds.Select(reads.Begin)] : [];
        await nodes.WaitingAsync(reading, Timeout);

        var closing = child.CloseAsync().AsTask();
        foreach (var read in reading)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => read.WaitAsync(Bound));
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => applying.WaitAsync(Bound));
        if (IsHeldInTheChild((ReloadMomentEnum)moment))
        {
            Assert.False(closing.IsCompleted, "The close did not wait for the reload, which stands inside the child.");
            held.Release();
        }

        await closing.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        memory.ExpectEverythingReturned();
        Assert.Equal((0, 0, 0), (setup.Time.LiveTimers, nodes.ReadTime.LiveTimers, nodes.PositionTime.LiveTimers));
        Assert.Equal(0, child.Budget.Charged);
    }

    private static bool IsHeldInTheChild(ReloadMomentEnum moment) =>
        moment is ReloadMomentEnum.Marked or ReloadMomentEnum.Swept or ReloadMomentEnum.Freed or ReloadMomentEnum.CaughtUp or ReloadMomentEnum.Published;

    // Every connection after the refusal was that of a child that holds nothing.
    private static void ExpectNothingNamed(ReloadingNodes nodes) =>
        Assert.All(nodes.Hellos()[2..], hello => Assert.Equal((false, 0UL, 0UL), (hello.HoldsDatabase, hello.History, hello.Sequence)));
}
