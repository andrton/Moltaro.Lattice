using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A wait for a position goes on over a reload within its own time, and succeeds only when the reloaded child has the
// position it names. The clock of the waits stands still, so a wait that ends was woken.
public sealed class PositionWaitsOverAReloadTests
{
    private const uint Nonce = 7;

    // Of the waits whose time a test lets pass, and what the first of them has left when the child reloads.
    private static readonly TimeSpan Patience = TimeSpan.FromHours(1);

    private static readonly TimeSpan Left = TimeSpan.FromMilliseconds(100);

    // The masters are MemoryOnly, whose line of leaderships is empty before the reload and after it. One wait names a
    // position the old load had: the child that reloads does not have it yet.
    [Fact]
    public async Task Waits_in_the_same_history_go_on_until_the_reloaded_child_is_Ready_and_succeed_then()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var child = nodes.Child;
        var seen = child.Position;
        var missed = Ahead(seen, 2);
        var before = WaitFor(child, missed);
        using var published = nodes.HoldAt(ReloadMomentEnum.Published);
        using var loading = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        Task[] waits = [before, WaitFor(child, seen), WaitFor(child, missed)];

        loading.Release();
        await nodes.ReachedAsync(ReloadMomentEnum.Published, published);
        await nodes.OtherWorkAsync();
        ExpectGoingOn(waits);

        published.Release();
        await Task.WhenAll(waits).WaitAsync(Bound);
        await new EntryReads(child).ExpectRoundAsync(2);
        await nodes.ReloadedAsync();
    }

    [Fact]
    public async Task Waits_begun_before_and_during_a_reload_end_when_their_own_time_is_up_and_not_a_tick_before()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var missed = Ahead(nodes.Child.Position, 2);
        var clock = nodes.PositionTime;
        var before = nodes.Child.WaitForPositionAsync(missed, Patience).AsTask();
        await clock.AdvanceOnceArmedAsync(Patience, Patience - Left);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var during = nodes.Child.WaitForPositionAsync(missed, Patience).AsTask();
        var end = clock.GetUtcNow() + Patience;
        await Eventually.HoldsAsync(() => (clock.TimersDueIn(Left), clock.TimersDueIn(Patience)) == (1, 1), "The waits armed no timers for the time they have left.");

        Pass(Left - Tick);
        ExpectGoingOn(before, during);
        await EndsAsync(before);

        Pass(end - Tick - clock.GetUtcNow());
        ExpectGoingOn(during);
        await EndsAsync(during);

        held.Release();
        await nodes.ReloadedAsync();

        // The reload may have woken the wait, which read its clock before the clock moved and arms its timer only now, to fall
        // due later by what it had left. So the clock moves on for a little, and never for a time that begins again.
        async Task EndsAsync(Task wait)
        {
            clock.Advance(Tick);
            await Eventually.HoldsAsync(() =>
            {
                Pass(TimeSpan.FromMilliseconds(1));
                return wait.IsCompleted;
            }, "A wait goes on when its own time is up.");
            await ErrorAsync(wait, LatticeErrorEnum.SynchronizationTimeout);
        }

        void Pass(TimeSpan later)
        {
            clock.Advance(later);
            clock.DeliverDueTimers();
        }
    }

    // The child is Ready before it wakes its waits. The first wait reads its clock in a hold of the gate that the wake needs,
    // from before the child is Ready, and the second one begins on that thread: after the child is Ready, before the wake.
    [Fact]
    public async Task A_wait_begun_between_the_end_of_a_reload_and_the_wake_of_the_waits_ends_when_the_child_has_its_position()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var (child, clock) = (nodes.Child, nodes.PositionTime);
        using var published = await nodes.ReloadUntilAsync(ReloadMomentEnum.Published);
        var next = Ahead(nodes.Master.Position, 1);
        var armed = clock.ArmCount;
        var wasReady = false;
        var coming = Task.CompletedTask;

        // The first time a wait reads is that of its beginning, and the next one that it reads at the gate.
        clock.OnNextTimestamp(() => clock.OnNextTimestamp(() =>
        {
            published.Release();
            wasReady = SpinWait.SpinUntil(() => child.State == LatticeDatabaseStateEnum.Ready, Bound);
            coming = WaitFor(child, next);
        }));
        await OwnThread.Run(() => WaitFor(child, nodes.Master.Position)).WaitAsync(Bound);
        Assert.True(wasReady, "The child did not become Ready while a wait held the gate of its clock.");

        // The second wait alone arms timers: one before the wake, and one when it waits again.
        var looks = clock.LookCount;
        await Eventually.HoldsAsync(() => clock.ArmCount == armed + 2 || clock.LookCount > looks + 1_000, "The wait was not woken.");
        Assert.True(clock.ArmCount == armed + 2, $"The wait that was woken looks at its clock again and again: {clock.Describe()}.");
        ExpectGoingOn(coming);

        Assert.Equal(next, (await ReloadSchema.WriteNoteAsync(nodes.Master, 1)).Position);
        await coming.WaitAsync(Bound);
        await nodes.ReloadedAsync();
    }

    // Its first frame tells the child whose history it loads. Until then the wait can still succeed.
    [Fact]
    public async Task Waits_for_a_position_of_the_old_history_end_with_HistoryMismatch_as_soon_as_the_child_takes_another()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var child = nodes.Child;
        var seen = child.Position;
        var before = WaitFor(child, Ahead(seen, 1));
        var next = await nodes.OpenMasterAsync(round: 7);
        using var answered = nodes.HoldAt(ReloadMomentEnum.Answered);
        using var loading = nodes.HoldAt(ReloadMomentEnum.Loading);

        nodes.TakeOver(next, round: 7);
        nodes.Link.Refusing = false;
        await nodes.ReachedAsync(ReloadMomentEnum.Answered, answered);
        ExpectGoingOn(before);

        answered.Release();
        await nodes.ReachedAsync(ReloadMomentEnum.Loading, loading);
        await ErrorAsync(before, LatticeErrorEnum.HistoryMismatch);
        await ErrorAsync(WaitFor(child, seen), LatticeErrorEnum.HistoryMismatch);
        var coming = WaitFor(child, next.Position);
        ExpectGoingOn(coming);

        loading.Release();
        await coming.WaitAsync(Bound);
        await nodes.ReloadedAsync();
    }

    // The history is the same, and the line of its leaderships is one longer after the reload.
    [Fact]
    public async Task Waits_for_a_change_the_child_missed_and_for_one_of_the_next_leadership_succeed_after_a_reload_from_a_master_opened_again()
    {
        var (store, _) = await FailoverNodes.LedByAsync(1);
        await using var master = await FailoverNodes.OpenMasterAsync(store);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        await Eventually.AtAsync(child, (await InsertAsync(master, 2)).Position);
        var missed = WaitFor(child, Ahead(child.Position, 1));
        link.Cut(refusing: true);
        await AwayAsync(child, LatticeStatusReasonEnum.ConnectionLost);
        await InsertAsync(master, 3);
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        await using var again = await FailoverNodes.OpenMasterAsync(store);
        var coming = WaitFor(child, (await InsertAsync(again, 4)).Position);
        ExpectGoingOn(missed, coming);
        link.LeadTo(again.ListenUri!);
        link.Refusing = false;

        await ReloadsOf.ExpectAsync(child, link, again.Position);
        await Task.WhenAll(missed, coming).WaitAsync(Bound);
        Assert.Equal([1, 2, 3, 4], KeysOf(child));
    }

    // The store failed over to a copy that lacks the last changes of the first master, one of which the child had. The next
    // master writes on from there, in a leadership the child does not know until it reloads.
    [Fact]
    public async Task Waits_over_a_reload_after_a_failover_are_decided_by_the_leaderships_of_the_new_load()
    {
        using var freed = new HeldEngineCallback();
        var (store, _) = await FailoverNodes.LedByAsync(1);
        await using var first = await FailoverNodes.OpenMasterAsync(store);
        await using var link = ReturningLink.Start(first.ListenUri!);
        await using var child = await OpenChildAsync(link, new EngineTestInputs
        {
            AtReloadStep = step =>
            {
                if (step == ReloadStepEnum.Freed)
                {
                    freed.Hold();
                }
            },
        });
        await Eventually.AtAsync(child, (await InsertAsync(first, 2)).Position);
        var standby = store.Copy();
        await InsertAsync(first, 3);
        var lost = (await InsertAsync(first, 4)).Position;
        await Eventually.AtAsync(child, lost);
        var never = WaitFor(child, Ahead(lost, 1));

        await using var next = await FailoverNodes.OpenMasterAsync(standby);
        link.Cut(refusing: true);
        await AwayAsync(child, LatticeStatusReasonEnum.ConnectionLost);
        var coming = WaitFor(child, (await InsertAsync(next, 5)).Position);
        link.LeadTo(next.ListenUri!);
        link.Refusing = false;
        await ReloadsOf.LoadsAgainAsync(link, refusedPass: 2);
        await freed.ReachedAsync();
        var had = WaitFor(child, lost);
        Assert.False(had.IsCompletedSuccessfully, "The child took a position for applied that it lost with its old load.");
        freed.Release();

        await ReloadsOf.ExpectAsync(child, link, next.Position);
        await coming.WaitAsync(Bound);
        await ErrorAsync(never, LatticeErrorEnum.HistoryMismatch);
        await ErrorAsync(had, LatticeErrorEnum.HistoryMismatch);
    }

    // Two masters of one leadership, which no store allows, made of two copies of one store and one random half. The second
    // is behind the child, so its load would take back what an application has seen. The child refuses it, tries again and
    // takes the first load that is not behind: one at the very position it had.
    [Fact]
    public async Task A_child_does_not_become_Ready_with_a_load_below_the_position_it_had_in_the_same_leadership()
    {
        var reads = new ControlledTime();
        var steps = new List<ReloadStepEnum>();
        var (store, _) = await FailoverNodes.LedByAsync(1);
        var twinStore = store.Copy();
        await using var first = await FailoverNodes.OpenMasterAsync(store, Nonce, time: new StillTime());
        await using var twin = await FailoverNodes.OpenMasterAsync(twinStore, Nonce, time: new StillTime());
        await using var link = ReturningLink.Start(first.ListenUri!);
        await using var child = await OpenChildAsync(link, new EngineTestInputs
        {
            ReloadReadTime = reads,

            // It tries again by itself, on the time of the machine; the time of its reads stands still.
            DeliveryTime = TimeProvider.System,
            AtReloadStep = step =>
            {
                lock (steps)
                {
                    steps.Add(step);
                }
            },
        });
        await InsertAsync(first, 2).WaitAsync(Bound);
        await InsertAsync(first, 3).WaitAsync(Bound);
        var had = (await InsertAsync(first, 4).WaitAsync(Bound)).Position;
        await Eventually.AtAsync(child, had);
        await InsertAsync(twin, 5).WaitAsync(Bound);
        var behind = (await InsertAsync(twin, 6).WaitAsync(Bound)).Position;
        Assert.Equal(Ahead(behind, 1), had);

        link.LeadTo(twin.ListenUri!);
        link.Cut();
        await ReloadsOf.LoadsAgainAsync(link, refusedPass: 2);
        await Eventually.HoldsAsync(() => link.Passes.Skip(2).Count(pass => pass.FromMaster.Any(frame => frame.Kind == FrameKindEnum.LoadEnd)) >= 3,
            () => $"The child, {child.State}, does not go on trying after a load that ended below its position.");
        ExpectNotPublished();
        var waiting = WaitFor(child, had);
        var reading = ReadingThread.Run(() => KeysOf(child));
        await ReadingThread.WaitingAsync([reading]);
        ExpectNotPublished();
        ExpectGoingOn(waiting, reading);

        Assert.Equal(had, (await InsertAsync(twin, 7).WaitAsync(Bound)).Position);
        await waiting.WaitAsync(Bound);
        var read = await reading.WaitAsync(Bound);
        Assert.Equal([1, 5, 6, 7], read);
        await Eventually.AtAsync(child, twin.Position);

        void ExpectNotPublished()
        {
            lock (steps)
            {
                Assert.DoesNotContain(ReloadStepEnum.Published, steps);
            }
        }
    }

    private static Task WaitFor(EngineDatabase child, LatticePosition position) =>
        child.WaitForPositionAsync(position, ReplicationNodes.BeyondTheBound).AsTask();

    private static void ExpectGoingOn(params Task[] waits) => Assert.All(waits, wait =>
        Assert.False(wait.IsCompleted, $"A wait ended before the reloaded child was Ready: {wait.Status}, {wait.Exception?.InnerException?.Message}"));
}
