using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A reload that is interrupted at any of its moments: the connection is lost, the master closes or faults and another
// one takes its place, or the child itself is closed.
public sealed class ReloadInterruptedTests
{
    // The old load is untouched, and stays so while no master can be reached.
    [Theory]
    [InlineData(ReloadMomentEnum.Asking)]
    [InlineData(ReloadMomentEnum.Answered)]
    [InlineData(ReloadMomentEnum.Accepted)]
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
        using var held = await nodes.ReloadPartlyUntilAsync((ReloadMomentEnum)moment);
        var reading = new EntryReads(child).Begin("get by class");
        await nodes.WaitingAsync([reading]);

        nodes.Link.Cut(refusing: true);
        held.Release();
        await nodes.UntilAsync(() => nodes.Says(LatticeDatabaseStateEnum.Connecting, LatticeConnectionStateEnum.Connecting, LatticeStatusReasonEnum.ConnectionLost),
            () => $"The child that lost its master during the load is {nodes.Describe()}.");
        await nodes.Link.AttemptAsync(nodes.Link.Attempts + 2);
        ReadingThread.ExpectWaiting([reading, applying]);
        await ErrorAsync(ReloadSchema.WriteNoteAsync(child, 1), LatticeErrorEnum.Unavailable);
        await ErrorAsync(child.Locks.AcquireExclusiveAsync(Team).AsTask(), LatticeErrorEnum.Unavailable);

        nodes.Link.Refusing = false;
        EntryReads.ExpectRound("get by class", 2, await reading.WaitAsync(Bound));
        await applying.WaitAsync(Bound);
        await nodes.ReloadedAsync();
        ExpectNothingNamed(nodes);
    }

    // Told that it needs a load, the child connects for it at once. A load that fails is an attempt that failed like any
    // other, whether the old data had gone or not.
    [Theory]
    [InlineData(FrameKindEnum.HelloReply)]
    [InlineData(FrameKindEnum.Blocks)]
    public async Task The_first_connection_for_a_load_comes_at_once_and_after_each_load_that_fails_the_child_pauses_for_longer(ushort lostAt)
    {
        await using var nodes = await PausedNodes.OpenAsync(100, 400);
        await using var next = await OpenMasterAsync(new EngineTestInputs { Time = new StillTime() });
        var written = await InsertAsync(next, 2);
        var failing = true;
        nodes.Link.FromMaster = (pass, frame) =>
        {
            if (pass.Number <= 2 || frame.Kind != (FrameKindEnum)lostAt || !Volatile.Read(ref failing))
            {
                return ValueTask.FromResult<WireFrame?>(frame);
            }

            pass.Cut();
            return ValueTask.FromResult<WireFrame?>(null);
        };
        nodes.Link.LeadTo(next.ListenUri!);
        nodes.Link.Cut();
        await ReloadsOf.LoadsAgainAsync(nodes.Link, refusedPass: 2);

        foreach (var pause in new[] { 100, 200, 400, 400 })
        {
            await nodes.PassPauseAsync(pause);
        }

        // The last load has failed before the next one is let through.
        await nodes.PauseArmedAsync(400);
        Volatile.Write(ref failing, false);
        await nodes.PassPauseAsync(400);
        await FollowsAtAsync(nodes.Child, written.Position);
        Assert.Equal([2], KeysOf(nodes.Child));
    }

    // The read or the callback that the end of the old load waits for keeps that data alive, and the child learns of the loss
    // once it has left.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_that_loses_the_connection_while_the_old_load_waits_for_a_read_loads_from_the_beginning_once_the_read_has_left(bool callback)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var inside = new HeldEngineCallback();
        if (!callback)
        {
            nodes.Child.ArmReadSwitch(_ => inside.Hold());
        }

        var last = callback ? reads.BeginView(byName: false, inside.Hold) : reads.BeginOne("get by class");
        await inside.ReachedAsync(last);
        await nodes.LoseTooMuchWithoutEntitiesAsync();
        await nodes.StepAsync(ReloadStepEnum.Marked);

        nodes.Link.Cut(refusing: true);
        await nodes.OtherWorkAsync();
        Assert.Equal([ReloadStepEnum.Marked], nodes.Steps);
        Assert.False(inside.HasContinued);
        inside.Release();
        Assert.Equal(1, await last.WaitAsync(Bound));
        await nodes.UntilAsync(() => nodes.Says(LatticeDatabaseStateEnum.Connecting, LatticeConnectionStateEnum.Connecting, LatticeStatusReasonEnum.ConnectionLost),
            () => $"The child that lost its master before its old load had ended is {nodes.Describe()}.");

        nodes.Link.Refusing = false;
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
        await nodes.WaitingAsync([reading]);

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
        using var held = await nodes.ReloadPartlyUntilAsync((ReloadMomentEnum)moment);
        var reading = new EntryReads(child).Begin("enumerate by class");
        await nodes.WaitingAsync([reading]);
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
    [InlineData(ReloadMomentEnum.Accepted)]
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
            await nodes.WaitingAsync([reading]);
        }
        else
        {
            await reading.WaitAsync(Bound);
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

    // Nobody closes the master. The child reads nothing while the master sends it more than the sockets take, so only the
    // fault can have ended the connection.
    [Fact]
    public async Task A_child_whose_master_faults_in_the_base_of_a_reload_ends_with_the_database_of_the_next_master()
    {
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { Data = 256 * 1024 });
        var first = nodes.Master;
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var reading = new EntryReads(nodes.Child).Begin("get by class");
        await nodes.WaitingAsync([reading]);
        nodes.TakeOver(await nodes.OpenMasterAsync(round: 7), round: 7, cut: false);
        Assert.Equal(1, first.Counters.ActiveCaptures);

        first.ArmFault(EngineFaultPointEnum.BeforePublication);
        await ErrorAsync(ReloadSchema.WriteNoteAsync(first, 1), LatticeErrorEnum.IndeterminateOutcome);

        await Eventually.HoldsAsync(() => ConnectionProbe.Count(first) == 0, () => "The Faulted master goes on with the load of its child.", Bound / 2);
        held.Release();
        nodes.Link.Refusing = false;
        EntryReads.ExpectRound("get by class", 7, await reading.WaitAsync(Bound));
        await nodes.ReloadedAsync();
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, first.State);
    }

    // The close ends every wait of the reload and of those who wait for it, each as a close ends it at any time, and gives
    // back the memory of whichever load there is. The link holds its frame until the child has closed: a close waits for
    // nothing of the master.
    [Theory]
    [InlineData(ReloadMomentEnum.Asking)]
    [InlineData(ReloadMomentEnum.Answered)]
    [InlineData(ReloadMomentEnum.Accepted)]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Swept)]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp)]
    [InlineData(ReloadMomentEnum.CaughtUp)]
    [InlineData(ReloadMomentEnum.Published)]
    public async Task A_child_closed_at_any_moment_of_a_reload_ends_its_reads_with_ObjectDisposedException_and_its_position_waits_with_Unavailable_and_holds_nothing(int moment)
    {
        var memory = new CountingNativeAllocator();
        var setup = new ReloadSetup { Allocator = memory };
        await using var nodes = await ReloadingNodes.OpenAsync(setup);
        var child = nodes.Child;
        var reads = new EntryReads(child);
        var applying = child.WaitForPositionAsync(Ahead(child.Position, 100), ReplicationNodes.BeyondTheBound).AsTask();
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);
        Task<long[]>[] reading = (ReloadMomentEnum)moment >= ReloadMomentEnum.Marked ? [.. EntryReads.Kinds.Select(reads.Begin)] : [];
        await nodes.WaitingAsync(reading);

        var closing = child.CloseAsync().AsTask();
        foreach (var read in reading)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => read.WaitAsync(Bound));
        }

        await ErrorAsync(applying, LatticeErrorEnum.Unavailable);
        if (IsHeldInTheChild((ReloadMomentEnum)moment))
        {
            Assert.False(closing.IsCompleted, "The close did not wait for the reload, which stands inside the child.");
            held.Release();
        }

        await closing.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        memory.ExpectEverythingReturned();
        await nodes.NoTimersAsync();
        Assert.Equal(0, child.Budget.Charged);
    }

    private static bool IsHeldInTheChild(ReloadMomentEnum moment) =>
        moment is ReloadMomentEnum.Marked or ReloadMomentEnum.Swept or ReloadMomentEnum.Freed or ReloadMomentEnum.CaughtUp or ReloadMomentEnum.Published;

    // Every connection after the refusal was that of a child that holds nothing.
    private static void ExpectNothingNamed(ReloadingNodes nodes) =>
        Assert.All(nodes.Hellos()[2..], hello => Assert.Equal((false, 0UL, 0UL), (hello.HoldsDatabase, hello.History, hello.Sequence)));
}
