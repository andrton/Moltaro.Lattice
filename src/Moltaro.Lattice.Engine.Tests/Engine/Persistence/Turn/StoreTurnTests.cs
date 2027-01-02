using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Turn;

// A waiter for the store's turn is bounded by TurnBound (DurableStore) from the latest of its join, the handover of the
// turn and the holder's last progress. A write whose holder makes no progress is refused with Unavailable just after
// that point, whichever way it waits; a status request reports Unknown at its own deadline; a check of the leadership
// tries again at its next interval. The master stays Ready: it faults only when the store has ended. The tests state
// the outcome on either side of the point, not how a wait is timed: they know a wait has begun (WaitingForTurn).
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_whose_holder_of_the_turn_makes_no_progress_is_refused_just_after_TurnBound_and_the_master_stays_Ready(
        bool rotationDue)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        var waits = new TurnWaits();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: leadership, recovery: Recovery,
            interval: Interval, waitingForTurn: waits.Begin);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);

        // A due generation sends a write without an ID to the turn before its admission; otherwise the publishing
        // thread waits for the turn with it. The master's own rotation does not run before the write waits: its timer
        // is not delivered.
        if (rotationDue)
        {
            time.Advance(2 * WriteCoordinator.GenerationDuration);
        }

        var release = await HoldTurnAsync(provider, leadership);
        try
        {
            var begun = waits.Begun;
            var write = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
            await waits.BegunAsync(begun, "The write did not wait for the turn.");

            time.Advance(TurnBound);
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

    // The write waits for the lookup of its receipt, which the turn covers, and not yet for its commit.
    [Fact]
    public async Task A_repeat_that_waits_for_its_lookup_is_refused_just_after_TurnBound_and_a_later_one_returns_the_original_result()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        var waits = new TurnWaits();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: leadership, recovery: Recovery,
            interval: Interval, waitingForTurn: waits.Begin);
        var pieces = master.Set<PieceSchema.Piece>();
        var original = await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);

        var release = await HoldTurnAsync(provider, leadership);
        try
        {
            var begun = waits.Begun;
            var repeat = pieces.InsertAsync(PieceSchema.Of(1, 4), original.OperationId).AsTask();
            await waits.BegunAsync(begun, "The repeat did not wait for the turn.");

            time.Advance(TurnBound);
            time.DeliverDueTimers();
            await FailureAsync(repeat, LatticeErrorEnum.Unavailable, original.OperationId);
            Assert.Empty(provider.Lookups);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(original, await pieces.InsertAsync(PieceSchema.Of(1, 4), original.OperationId).AsTask().WaitAsync(Bound));
        Assert.Single(provider.Journal);
    }

    // A write refused before its bound would have left the queue of the turn by the time its holder leaves.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_whose_holder_of_the_turn_makes_no_progress_is_not_refused_before_TurnBound_and_commits_once_the_holder_leaves(
        bool rotationDue)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        var waits = new TurnWaits();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: leadership, recovery: Recovery,
            interval: Interval, waitingForTurn: waits.Begin);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        if (rotationDue)
        {
            time.Advance(2 * WriteCoordinator.GenerationDuration);
        }

        var release = await HoldTurnAsync(provider, leadership);
        Task<LatticeWriteResult> write;
        try
        {
            var begun = waits.Begun;
            write = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
            await waits.BegunAsync(begun, "The write did not wait for the turn.");

            time.Advance(TurnBound - Tick);
            time.DeliverDueTimers();
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.True((await write.WaitAsync(Bound)).Changed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [Fact]
    public async Task A_write_waiting_for_the_turn_behind_a_batch_whose_transfer_takes_three_TurnBounds_commits()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var waits = new TurnWaits();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: new ControlledTime(),
            recovery: Recovery, interval: TimeSpan.FromDays(1), waitingForTurn: waits.Begin);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);

        // The store keeps taking the batch, a step at a time, until the generation is due and the write waits for the
        // turn; then for three TurnBounds more. No timer is delivered before the write waits, so that nothing else
        // begins to wait for the turn first.
        var due = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commits = provider.Commits.Count;
        provider.Committing = async _ =>
        {
            if (provider.Commits.Count != commits + 1 || due.Task.IsCompleted)
            {
                return;
            }

            Transfer(provider, time, WriteCoordinator.GenerationDuration, deliver: false);
            due.SetResult();
            await waiting.Task.WaitAsync(Bound);
            Transfer(provider, time, 3 * TurnBound, deliver: true);
        };

        var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(2, 4));
        batch.Insert(PieceSchema.Of(3, 4));
        var committing = batch.CommitAsync().AsTask();
        await due.Task.WaitAsync(Bound);
        var begun = waits.Begun;
        var write = pieces.InsertAsync(PieceSchema.Of(4, 4)).AsTask();
        await waits.BegunAsync(begun, "The write did not wait for the turn.");
        waiting.SetResult();

        Assert.True((await committing.WaitAsync(Bound)).Changed);
        Assert.True((await write.WaitAsync(Bound)).Changed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    // The handover of the turn restarts the bound of the write that waits behind both holders.
    [Fact]
    public async Task Two_recoveries_in_a_row_that_together_outlast_TurnBound_leave_the_master_Ready_and_the_write_waiting_behind_them_commits()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        var waits = new TurnWaits();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: leadership, recovery: Recovery,
            interval: Interval, waitingForTurn: waits.Begin);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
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
        await Eventually.HoldsAsync(() => store.HasRefused, "The rotation did not recover.");

        // The second holder waits next: the check of the leadership. Then the write, which waits behind both. The count
        // of arms is taken before every pause that the steps below deliver.
        var arms = leadership.ArmCount;
        var begun = waits.Begun;
        await leadership.AdvanceOnceArmedAsync(Interval, Interval);
        await waits.BegunAsync(begun, "The check of the leadership did not wait for the turn.");
        begun = waits.Begun;
        var write = pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask();
        await waits.BegunAsync(begun, "The write did not wait for the turn.");
        time.Advance(TurnBound - Step);
        time.DeliverDueTimers();

        // The store comes back for the rotation and goes again for the check, which takes the turn. Nearly TurnBound passes
        // again: the write has waited longer than TurnBound behind two holders, each for less.
        store.LetOneThrough();
        await StepAsync(leadership, arms, () => store.HasRefused);
        time.Advance(TurnBound - Step);
        time.DeliverDueTimers();

        store.LetThrough();
        await StepAsync(leadership, arms, () => rotating.IsCompleted && write.IsCompleted);
        Assert.True((await rotating.WaitAsync(Bound)).Changed);
        Assert.True((await write.WaitAsync(Bound)).Changed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    // Its own deadline is PersistenceAttemptTimeout, the wait for the turn included (ILatticeDatabase.GetOperationStatusAsync).
    [Fact]
    public async Task A_status_request_that_does_not_get_the_turn_reports_Unknown_at_its_deadline_and_the_master_stays_Ready()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        var waits = new TurnWaits();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: leadership, recovery: Recovery,
            interval: Interval, waitingForTurn: waits.Begin);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);

        var release = await HoldTurnAsync(provider, leadership);
        try
        {
            var begun = waits.Begun;
            var status = master.GetOperationStatusAsync(written.OperationId).AsTask();
            await waits.BegunAsync(begun, "The status request did not wait for the turn.");

            time.Advance(Attempt);
            time.DeliverDueTimers();
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await status.WaitAsync(Bound)).State);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    // The holder is the lookup of a repeat that the store keeps, whatever its token says. Both clocks move by TurnBound, so
    // that the wait of the check ends on whichever it counts.
    [Fact]
    public async Task A_check_of_the_leadership_that_does_not_get_the_turn_leaves_the_master_Ready_and_checks_again_at_its_next_interval()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        var waits = new TurnWaits();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: leadership, recovery: Recovery,
            interval: Interval, waitingForTurn: waits.Begin);
        var pieces = master.Set<PieceSchema.Piece>();
        var original = await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);

        using var held = new HeldEngineCallback();
        provider.LookingUp = _ => held.HoldAsync();
        var repeat = pieces.InsertAsync(PieceSchema.Of(1, 4), original.OperationId).AsTask();
        await held.ReachedAsync(repeat);
        var confirmations = provider.Confirmations;
        try
        {
            await Eventually.HoldsAsync(() => leadership.ArmedTimers > 0, "The check of the leadership did not wait for its interval.");
            var begun = waits.Begun;
            leadership.Advance(Interval);
            leadership.DeliverDueTimers();
            await waits.BegunAsync(begun, "The check of the leadership did not wait for the turn.");

            var checks = leadership.ArmCount;
            time.Advance(TurnBound);
            leadership.Advance(TurnBound);
            time.DeliverDueTimers();
            leadership.DeliverDueTimers();
            await Eventually.HoldsAsync(() => leadership.ArmCount > checks && leadership.HasTimerDueIn(Interval),
                "The check of the leadership did not wait for its next interval.");
            Assert.Equal(confirmations, provider.Confirmations);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        }
        finally
        {
            held.Release();
        }

        await Eventually.EndsAsync(repeat);
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await Eventually.HoldsAsync(() => provider.Confirmations > confirmations, "The check of the leadership did not check again at its next interval.");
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

    // Under the commit's hook: the store takes the commit for the time given, reporting progress at every step, and with
    // deliver the timers that fall due are delivered at every step.
    private static void Transfer(ControlledProvider provider, ControlledTime time, TimeSpan duration, bool deliver)
    {
        for (var moved = TimeSpan.Zero; moved < duration; moved += Step)
        {
            provider.CommitProgress!();
            time.Advance(Step);
            if (deliver)
            {
                time.DeliverDueTimers();
            }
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

    // The waits for the turn that have begun (EngineTestInputs.WaitingForTurn), whoever the caller.
    private sealed class TurnWaits
    {
        private int _begun;

        public int Begun => Volatile.Read(ref _begun);

        public void Begin() => Interlocked.Increment(ref _begun);

        // Until a wait has begun beyond the count given.
        public Task BegunAsync(int count, string failure) => Eventually.HoldsAsync(() => Begun > count, failure);
    }

    // A store whose confirmations of the leadership fail until it is let through, once or for good.
    private sealed class FlappingStore
    {
        private readonly Lock _gate = new();
        private int _passes;
        private bool _hasRefused;

        public FlappingStore(ControlledProvider provider)
        {
            provider.Confirming = _ => TryPass()
                ? Task.FromResult(true)
                : Task.FromException<bool>(new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached."));
        }

        // Whether a confirmation was refused, after LetOneThrough only one that came after the pass was used: whichever comes
        // next uses it, also one of the same holder that was already on its way.
        public bool HasRefused
        {
            get
            {
                lock (_gate)
                {
                    return _hasRefused;
                }
            }
        }

        public void LetOneThrough()
        {
            lock (_gate)
            {
                _passes = 1;
                _hasRefused = false;
            }
        }

        public void LetThrough()
        {
            lock (_gate)
            {
                _passes = int.MaxValue;
            }
        }

        private bool TryPass()
        {
            lock (_gate)
            {
                if (_passes == 0)
                {
                    _hasRefused = true;
                    return false;
                }

                _passes--;
                return true;
            }
        }
    }
}
