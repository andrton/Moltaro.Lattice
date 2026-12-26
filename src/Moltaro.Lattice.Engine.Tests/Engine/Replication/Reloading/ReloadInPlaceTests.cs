using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A child that only a load can bring on loads the database again by itself, as the same instance, and serves what it has
// until the new load comes (docs/design/milestone-1-engine-contract.md, "Coming back" and "Loading again").
public sealed class ReloadInPlaceTests
{
    // Its number is what tells the master that no other child took its place.
    [Fact]
    public async Task A_child_that_lacks_what_its_master_no_longer_holds_loads_again_as_the_same_instance_and_follows_its_master()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();

        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync();

        var hellos = nodes.Hellos();
        Assert.Equal(3, hellos.Length);
        Assert.False(hellos[2].HoldsDatabase);
        Assert.Equal((0UL, 0UL), (hellos[2].History, hellos[2].Sequence));
        Assert.All(hellos, hello => Assert.Equal(hellos[0].Instance, hello.Instance));
        Assert.Equal([ReloadStepEnum.Marked, ReloadStepEnum.Swept, ReloadStepEnum.Freed, ReloadStepEnum.CaughtUp, ReloadStepEnum.Published], nodes.Steps);

        await ReloadSchema.WriteNoteAsync(nodes.Master, 1);
        var own = await ReloadSchema.WriteNoteAsync(nodes.Child, 2).WaitAsync(Bound);
        Assert.Equal(nodes.Master.Position, own.Position);
        await using var held = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        Assert.Null(await nodes.Master.Locks.TryAcquireExclusiveAsync(Team));
        await nodes.FollowsAsync();

        // A loss after a reload is a loss like any other: the child goes on from what it has.
        nodes.Link.Cut();
        await ResumedAsync(nodes.Child, nodes.Link, pass: 4);
    }

    // A master of another history, as a MemoryOnly one that was opened again, is loaded from its beginning, also when it
    // has written less than the child had seen: a read that names no position returns what is there now.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_whose_master_has_another_history_loads_its_database_also_when_that_is_at_a_lower_position(bool lower)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        await WriteNotesAsync(nodes.Master, lower ? 5 : 0);
        await Eventually.AtAsync(nodes.Child, nodes.Master.Position);
        var before = nodes.Child.Position;
        var next = await nodes.OpenMasterAsync(round: 7);
        await WriteNotesAsync(next, lower ? 0 : 5);

        nodes.TakeOver(next, round: 7);
        nodes.Link.Refusing = false;
        await nodes.ReloadedAsync();

        var after = nodes.Child.Position;
        Assert.NotEqual(before.History, after.History);
        Assert.Equal(lower, after.Sequence < before.Sequence);
        await ErrorAsync(nodes.Child.WaitForPositionAsync(before, ReplicationNodes.BeyondTheBound).AsTask(), LatticeErrorEnum.HistoryMismatch);
    }

    // An empty master sends a load of no entity, and a child of one has a load to give up all the same.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_child_reloads_into_an_empty_database_and_out_of_one(bool heldOne, bool findsOne)
    {
        await using var first = await OpenMasterAsync();
        await using var next = await OpenMasterAsync();
        if (heldOne)
        {
            await InsertAsync(first, 1);
        }

        if (findsOne)
        {
            await InsertAsync(next, 2);
        }

        await using var link = ReturningLink.Start(first.ListenUri!);
        await using var child = await OpenChildAsync(link);
        Assert.Equal(KeysOf(first), KeysOf(child));
        link.LeadTo(next.ListenUri!);
        link.Cut();

        await ReloadsOf.ExpectAsync(child, link, next.Position);
        Assert.Equal(KeysOf(next), KeysOf(child));
        var own = await InsertAsync(child, 3).WaitAsync(Bound);
        Assert.Equal(next.Position, own.Position);
        Assert.Equal(KeysOf(next), KeysOf(child));
    }

    // The store failed over to a copy that lacks the last change of the first master. The next master says in its line where
    // the leadership of the first one ended, also before it has written anything itself: its position then still names that
    // leadership, at a lower sequence.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_whose_leadership_ended_before_its_position_loads_from_the_next_master_and_its_position_goes_back(bool hasWritten)
    {
        var steps = 0;
        var (store, _) = await FailoverNodes.LedByAsync(1);
        await using var first = await FailoverNodes.OpenMasterAsync(store);
        await using var link = ReturningLink.Start(first.ListenUri!);
        await using var child = await OpenChildAsync(link, new EngineTestInputs { AtReloadStep = _ => Interlocked.Increment(ref steps) });
        await Eventually.AtAsync(child, (await InsertAsync(first, 2)).Position);
        var standby = store.Copy();
        await InsertAsync(first, 3);
        var lost = await InsertAsync(first, 4);
        await Eventually.AtAsync(child, lost.Position);

        await using var next = await FailoverNodes.OpenMasterAsync(standby);
        if (hasWritten)
        {
            await InsertAsync(next, 5);
        }

        Assert.Equal(!hasWritten, next.Position.Leadership == lost.Position.Leadership);
        Assert.True(next.Position.Sequence < lost.Position.Sequence);
        link.LeadTo(next.ListenUri!);
        link.Cut();

        await ReloadsOf.ExpectAsync(child, link, next.Position);
        Assert.Equal(hasWritten ? [1, 2, 5] : [1, 2], KeysOf(child));
        Assert.True(Volatile.Read(ref steps) > 0, "The child came to the position without a reload.");
        FailoverNodes.ExpectRefusedAtOnce(child, lost.Position);
        FailoverNodes.ExpectApplied(child, next.Position);
    }

    // Neither the loss nor the refusal nor the connection of the reload takes anything away from a reader.
    [Theory]
    [InlineData(ReloadMomentEnum.Asking)]
    [InlineData(ReloadMomentEnum.Answered)]
    [InlineData(ReloadMomentEnum.Accepted)]
    public async Task Until_the_first_frame_of_the_new_load_the_child_serves_what_it_has_and_says_that_it_needs_a_load(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        var before = nodes.Child.Position;
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);

        await AwayAsync(nodes.Child, LatticeStatusReasonEnum.ReloadRequired);
        Assert.Equal(before, nodes.Child.Position);
        await reads.ExpectRoundAsync(1);
        Assert.Equal(0, nodes.ReadTime.LiveTimers);
        await ErrorAsync(ReloadSchema.WriteNoteAsync(nodes.Child, 1), LatticeErrorEnum.Unavailable);
        await ErrorAsync(nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask(), LatticeErrorEnum.Unavailable);
        Assert.Empty(nodes.Steps);

        held.Release();
        await nodes.ReloadedAsync();
    }

    // The master loads one child at a time. Two others are ahead of the child, so it is told once that a turn went to
    // another, and it still has its data then.
    [Fact]
    public async Task A_child_that_waits_for_its_turn_to_load_serves_what_it_has()
    {
        var turns = new Queue<HeldEngineCallback>();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            BeforeChildLoadReservation = _ =>
            {
                HeldEngineCallback? turn;
                lock (turns)
                {
                    turns.TryDequeue(out turn);
                }

                turn?.Hold();
            },
        });
        await InsertAsync(master, 1);
        await using var stranger = await OpenMasterAsync();
        await InsertAsync(stranger, 2);
        await using var link = ReturningLink.Start(stranger.ListenUri!);
        await using var child = await OpenChildAsync(link);
        using var first = new HeldEngineCallback();
        using var second = new HeldEngineCallback();
        lock (turns)
        {
            turns.Enqueue(first);
            turns.Enqueue(second);
        }

        var ahead = ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs());
        await first.ReachedAsync(ahead);
        var next = ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs());
        await TurnMaster.WaitingAsync(master, 1);
        link.LeadTo(master.ListenUri!);
        link.Cut();
        await ReloadsOf.LoadsAgainAsync(link, refusedPass: 2);
        await TurnMaster.WaitingAsync(master, 2);

        first.Release();
        await second.ReachedAsync(next);
        await Eventually.HoldsAsync(() => link.Passes[^1].FromMaster.Any(frame => frame.Kind == FrameKindEnum.Waiting), "The child was not told that the turn went to another.");
        await AwayAsync(child, LatticeStatusReasonEnum.ReloadRequired);
        Assert.Equal([2], KeysOf(child));

        second.Release();
        await ReloadsOf.ExpectAsync(child, link, master.Position);
        Assert.Equal([1], KeysOf(child));
        await (await ahead).DisposeAsync();
        await (await next).DisposeAsync();
    }

    // What the child says of itself while it reloads. Everything asked here answers at once, so nothing it needs is held
    // over a wait of the reload.
    [Theory]
    [InlineData(ReloadMomentEnum.Marked, LatticeDatabaseStateEnum.Loading)]
    [InlineData(ReloadMomentEnum.Swept, LatticeDatabaseStateEnum.Loading)]
    [InlineData(ReloadMomentEnum.Freed, LatticeDatabaseStateEnum.Loading)]
    [InlineData(ReloadMomentEnum.Loading, LatticeDatabaseStateEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp, LatticeDatabaseStateEnum.CatchingUp)]
    [InlineData(ReloadMomentEnum.CaughtUp, LatticeDatabaseStateEnum.CatchingUp)]
    [InlineData(ReloadMomentEnum.Published, LatticeDatabaseStateEnum.CatchingUp)]
    public async Task A_child_that_reloads_says_so_and_is_connected_and_leaves_no_question_about_it_unanswered(int moment, LatticeDatabaseStateEnum state)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);

        var status = await OwnThread.Run(nodes.Child.GetLocalStatus).WaitAsync(Bound);
        Assert.Equal((state, LatticeConnectionStateEnum.Connected, LatticeStatusReasonEnum.None), (status.State, status.Connection, status.Reason));
        Assert.Null(status.Position);
        await ErrorAsync(OwnThread.Run(() => nodes.Child.Position), LatticeErrorEnum.Unavailable);
        Assert.Equal(state, nodes.Child.State);
        Assert.False(held.HasContinued);

        held.Release();
        await nodes.ReloadedAsync();
    }

    // The place where the position the old load showed last stays known: later work decides by it which changes an
    // application missed.
    [Theory]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Freed)]
    public async Task The_position_the_old_load_showed_last_is_known_before_that_load_goes(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var last = (await ReloadSchema.WriteNoteAsync(nodes.Master, 1)).Position;
        await Eventually.AtAsync(nodes.Child, last);

        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);

        Assert.Equal(last, nodes.Child.LastVisible);
        held.Release();
        await nodes.ReloadedAsync();
    }

    private static async Task WriteNotesAsync(EngineDatabase master, int count)
    {
        for (var note = 1; note <= count; note++)
        {
            await ReloadSchema.WriteNoteAsync(master, note);
        }
    }
}
