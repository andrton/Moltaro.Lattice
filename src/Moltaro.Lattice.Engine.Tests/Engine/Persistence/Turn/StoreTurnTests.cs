using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Turn;

// A write waits for the store's turn while its holder makes progress, and TurnBound (DurableStore) counts from that
// progress. A write whose holder makes none is refused with Unavailable just after TurnBound, whichever way it waits
// for the turn, and the master stays Ready: it faults only when the store has ended. The turn and the attempts run on
// the operation clock, the recoveries and the check of the leadership on the clock of the leadership.
public sealed class StoreTurnTests
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Recovery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    // The recovery wait and two attempts.
    private static readonly TimeSpan TurnBound = Recovery + Attempt + Attempt;

    // Shorter than an attempt: the time a store that keeps taking a commit spends between two reports of progress.
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false, Skip = NotBuiltYet.Reason)]
    [InlineData(true)]
    public async Task A_write_whose_holder_of_the_turn_makes_no_progress_is_refused_just_after_TurnBound_and_not_before_and_the_master_stays_Ready(
        bool rotationDue)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: leadership, recovery: Recovery, interval: Interval);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));

        // A due generation sends a write without an ID to the turn before its admission; otherwise the publishing
        // thread waits for the turn with it. The master's own rotation does not run: its timer is not delivered.
        if (rotationDue)
        {
            time.Advance(2 * WriteCoordinator.GenerationDuration);
        }

        var release = await HoldTurnAsync(provider, leadership);
        try
        {
            var turns = time.ArmCount;
            var write = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
            await WaitingForTurnAsync(time, turns);

            time.Advance(TurnBound - TimeSpan.FromTicks(1));
            time.DeliverDueTimers();
            Assert.True(time.HasTimerDueIn(TimeSpan.FromTicks(1)), "The wait for the turn ended before TurnBound.");
            Assert.False(write.IsCompleted);

            time.Advance(TimeSpan.FromTicks(1));
            time.DeliverDueTimers();
            var refused = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.True((await pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask().WaitAsync(Bound)).Changed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task A_write_waiting_for_the_turn_behind_a_batch_whose_transfer_takes_three_TurnBounds_commits()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: new ControlledTime(),
            recovery: Recovery, interval: TimeSpan.FromDays(1));
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));

        // The store keeps taking the batch, a step at a time, until the generation is due and the write waits for the
        // turn; then for three TurnBounds more.
        var due = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commits = provider.Commits.Count;
        provider.Committing = async _ =>
        {
            if (provider.Commits.Count != commits + 1 || due.Task.IsCompleted)
            {
                return;
            }

            Transfer(provider, time, WriteCoordinator.GenerationDuration);
            due.SetResult();
            await waiting.Task.WaitAsync(Bound);
            Transfer(provider, time, 3 * TurnBound);
        };

        var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(2, 4));
        batch.Insert(PieceSchema.Of(3, 4));
        var committing = batch.CommitAsync().AsTask();
        await due.Task.WaitAsync(Bound);
        var turns = time.ArmCount;
        var write = pieces.InsertAsync(PieceSchema.Of(4, 4)).AsTask();
        await WaitingForTurnAsync(time, turns);
        waiting.SetResult();

        Assert.True((await committing.WaitAsync(Bound)).Changed);
        Assert.True((await write.WaitAsync(Bound)).Changed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Two_recoveries_in_a_row_that_together_outlast_TurnBound_leave_the_master_Ready_and_the_write_waiting_behind_them_commits()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: leadership, recovery: Recovery, interval: Interval);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));
        time.Advance(2 * WriteCoordinator.GenerationDuration);

        // A flapping store: the rotation's commit loses the connection, the store comes back for one confirmation, and
        // is gone again for the check of the leadership that holds the turn next.
        var store = new FlappingStore(provider);
        var lost = false;
        provider.Committing = _ =>
        {
            if (lost)
            {
                return Task.CompletedTask;
            }

            lost = true;
            return Task.FromException(new LatticeException(LatticeErrorEnum.LeadershipLost, "The connection of the store has ended."));
        };

        // The first holder: the rotation before the admission of a write without an ID, in its recovery.
        var rotating = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        await Eventually.HoldsAsync(() => store.Refused > 0, "The rotation did not recover.");

        // The second holder waits next: the check of the leadership. Then the write, which waits behind both. The count
        // of arms is taken before every pause that the steps below deliver.
        var arms = leadership.ArmCount;
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await WaitingForTurnAsync(leadership, arms);
        var turns = time.ArmCount;
        var write = pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask();
        await WaitingForTurnAsync(time, turns);
        time.Advance(TurnBound - Step);
        time.DeliverDueTimers();

        // The store comes back for the rotation and goes again for the check, which takes the turn. Nearly TurnBound passes
        // again: the write has waited longer than TurnBound behind two holders, each for less.
        var refused = store.Refused;
        store.LetOneThrough();
        await StepAsync(leadership, arms, () => store.Refused > refused);
        time.Advance(TurnBound - Step);
        time.DeliverDueTimers();

        store.LetThrough();
        await StepAsync(leadership, arms, () => rotating.IsCompleted && write.IsCompleted);
        Assert.True((await rotating.WaitAsync(Bound)).Changed);
        Assert.True((await write.WaitAsync(Bound)).Changed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    // The check of the leadership takes the turn and its confirmation hangs whatever its token says: a holder that
    // makes no progress, until the returned source is completed.
    private static async Task<TaskCompletionSource> HoldTurnAsync(ControlledProvider provider, ControlledTime leadership)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmations = provider.Confirmations;
        provider.Confirming = async _ =>
        {
            await release.Task.WaitAsync(Bound);
            return true;
        };
        await Eventually.HoldsAsync(() => leadership.ArmedTimers > 0, "The check of the leadership did not wait for its interval.");
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await Eventually.HoldsAsync(() => provider.Confirmations > confirmations, "The check of the leadership did not take the turn.");
        return release;
    }

    // Waits until a wait for the turn, armed on the clock after the count of arms given, falls due in TurnBound.
    private static Task WaitingForTurnAsync(ControlledTime clock, int arms) =>
        Eventually.HoldsAsync(() => clock.ArmCount > arms && clock.HasTimerDueIn(TurnBound), "Nothing waited for the turn.");

    // Under the commit's hook: the store takes the commit for the time given, reporting progress at every step.
    private static void Transfer(ControlledProvider provider, ControlledTime time, TimeSpan duration)
    {
        for (var moved = TimeSpan.Zero; moved < duration; moved += Step)
        {
            provider.CommitProgress!();
            time.Advance(Step);
            time.DeliverDueTimers();
        }
    }

    // Moves the clock of the leadership through the pauses of the recoveries, a step each time the master arms a
    // timer on it, until the condition holds.
    private static async Task StepAsync(ControlledTime leadership, int arms, Func<bool> until)
    {
        while (true)
        {
            await Eventually.HoldsAsync(() => until() || leadership.ArmCount > arms, "The master armed no timer for its next attempt.");
            if (until())
            {
                return;
            }

            arms = leadership.ArmCount;
            leadership.Advance(TimeSpan.FromSeconds(1));
            leadership.DeliverDueTimers();
        }
    }

    // A store whose confirmations of the leadership fail until it is let through, once or for good.
    private sealed class FlappingStore
    {
        private int _refused;
        private int _passes;

        public FlappingStore(ControlledProvider provider)
        {
            provider.Confirming = _ =>
            {
                var passes = Volatile.Read(ref _passes);
                if (passes != 0)
                {
                    if (passes == 1)
                    {
                        Volatile.Write(ref _passes, 0);
                    }

                    return Task.FromResult(true);
                }

                Interlocked.Increment(ref _refused);
                return Task.FromException<bool>(new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached."));
            };
        }

        public int Refused => Volatile.Read(ref _refused);

        public void LetOneThrough() => Volatile.Write(ref _passes, 1);

        public void LetThrough() => Volatile.Write(ref _passes, 2);
    }
}
