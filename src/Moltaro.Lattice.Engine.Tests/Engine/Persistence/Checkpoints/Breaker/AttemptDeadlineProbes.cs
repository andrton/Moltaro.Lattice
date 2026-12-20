using System.Diagnostics;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Breaker;

// Each attempt of a checkpoint on the store, a read of the journal, a save or the move of the base, has a deadline of
// PersistenceAttemptTimeout on the checkpoint's clock, which the caller's token ends too; each entry of a read arms it
// again (Checkpoint.AttemptDeadline). These probes run on the system clock, as an instance runs without test inputs:
// the deadline still cancels a held attempt at about its time, and the close cancels the attempt of a checkpoint it
// ends at once. The test store holds the attempt given until its token is cancelled.
public sealed class AttemptDeadlineProbes
{
    private const long Page = UnsavedChanges.PageIds;

    private static readonly TimeSpan Attempt = TimeSpan.FromMilliseconds(400);

    // Longer than any probe here waits for a cancellation that is due at once.
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    // How much later than its due time a timer of the system may end a held attempt on a quiet machine.
    private static readonly TimeSpan Late = TimeSpan.FromSeconds(3);

    [Theory]
    [InlineData("the start of a read of the journal")]
    [InlineData("the second entry of a read of the journal")]
    [InlineData("a save")]
    public async Task An_attempt_held_past_the_attempt_timeout_on_the_system_clock_is_cancelled_at_about_that_time_and_leaves_the_base_UnlistedSince_and_the_rows_as_before(string held)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: Attempt);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        var since = master.UnlistedSince;
        var based = provider.Head.BaseSequence;
        var saves = provider.Saves.Count;
        var moves = provider.Moves.Count;
        var hold = Hold(provider, held);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.CheckpointAsync().WaitAsync(Bound));

        Assert.InRange(await hold.Cancelled.WaitAsync(Bound), Attempt / 2, Attempt + Late);
        Assert.Equal(based, provider.Head.BaseSequence);
        Assert.Equal(saves, provider.Saves.Count);
        Assert.Equal(moves, provider.Moves.Count);
        Assert.Equal(since, master.UnlistedSince);
        Assert.Equal(deleted.Count, RowsOf(provider, deleted));
    }

    // Every save has committed when the move is held, so the rows are removed and UnlistedSince is taken; the base
    // stays where it was until the next checkpoint moves it.
    [Fact]
    public async Task A_move_of_the_base_held_past_the_attempt_timeout_on_the_system_clock_is_cancelled_at_about_that_time_and_the_next_checkpoint_moves_the_base_and_loses_no_delete()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: Attempt);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        var based = provider.Head.BaseSequence;
        var moves = provider.Moves.Count;
        var hold = Hold(provider, "a move of the base");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.CheckpointAsync().WaitAsync(Bound));

        Assert.InRange(await hold.Cancelled.WaitAsync(Bound), Attempt / 2, Attempt + Late);
        Assert.Equal(based, provider.Head.BaseSequence);
        Assert.Equal(moves, provider.Moves.Count);

        var saved = await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Equal(saved.Position, provider.Head.BaseSequence);
        Assert.Null(master.UnlistedSince);
        Assert.Equal(0, RowsOf(provider, deleted));
    }

    // The test store yields each of the four entries of one read 0.4 of the attempt timeout of the system clock after
    // the one before: each comes within the timeout, and the read takes longer than it.
    [Fact]
    public async Task Entries_of_one_read_that_each_come_within_the_attempt_timeout_on_the_system_clock_and_together_take_longer_are_saved()
    {
        var attempt = TimeSpan.FromSeconds(1);
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: attempt);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        provider.ReadingEntry = cancellationToken => Task.Delay(attempt * 0.4, cancellationToken);
        var reads = provider.JournalReads.Count;
        var clock = Stopwatch.StartNew();

        await master.CheckpointAsync().WaitAsync(Bound);

        Assert.True(clock.Elapsed > attempt, "The read took no longer than one attempt timeout.");
        Assert.Equal(1, provider.JournalReads.Count - reads);
        Assert.Equal(4, provider.JournalEntriesRead);
        Assert.Null(master.UnlistedSince);
        Assert.Equal(0, RowsOf(provider, deleted));
    }

    // The attempt timeout is long, so that only the close can end the attempt within the time asserted.
    [Theory]
    [InlineData("the start of a read of the journal")]
    [InlineData("the second entry of a read of the journal")]
    [InlineData("a save")]
    [InlineData("a move of the base")]
    public async Task The_close_of_the_master_during_a_held_attempt_of_a_checkpoint_cancels_the_attempt_at_once_and_completes(string held)
    {
        var provider = new ControlledProvider();
        var master = await OpenAsync(provider, attempt: Long);
        try
        {
            await DeleteFourUnlistedAsync(master, provider);
            var hold = Hold(provider, held);
            var checkpoint = master.CheckpointAsync();
            await hold.Started.WaitAsync(Bound);
            var clock = Stopwatch.StartNew();

            var closing = master.CloseAsync().AsTask();

            await hold.Cancelled.WaitAsync(Bound);
            var cancelledAfter = clock.Elapsed;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checkpoint.WaitAsync(Bound));
            await closing.WaitAsync(Bound);
            Assert.True(cancelledAfter < Late, $"The close cancelled the held attempt {cancelledAfter} after it began.");
            Assert.True(clock.Elapsed < Late, $"The close completed {clock.Elapsed} after it began.");
        }
        finally
        {
            await master.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_caller_that_cancels_a_checkpoint_during_a_held_read_of_the_journal_cancels_the_read_at_once_and_the_next_checkpoint_removes_the_rows()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: Long);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        var since = master.UnlistedSince;
        var hold = Hold(provider, "the second entry of a read of the journal");
        using var caller = new CancellationTokenSource();
        var checkpoint = master.CheckpointAsync(caller.Token);
        await hold.Started.WaitAsync(Bound);
        var clock = Stopwatch.StartNew();

        await caller.CancelAsync();

        await hold.Cancelled.WaitAsync(Bound);
        var cancelledAfter = clock.Elapsed;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checkpoint.WaitAsync(Bound));
        Assert.True(cancelledAfter < Late, $"The caller's cancellation ended the held read {cancelledAfter} after it began.");
        Assert.Equal(since, master.UnlistedSince);
        Assert.Equal(deleted.Count, RowsOf(provider, deleted));

        await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Null(master.UnlistedSince);
        Assert.Equal(0, RowsOf(provider, deleted));
    }

    // The checkpoint the worker runs on its own is not the caller's: the close lets it end, so a held attempt ends at its
    // deadline, and the close does not save again after a checkpoint that failed during it.
    [Fact]
    public async Task The_close_of_a_master_whose_worker_holds_an_attempt_completes_within_about_the_attempt_timeout_of_the_system_clock()
    {
        var attempt = TimeSpan.FromSeconds(1);
        var provider = new ControlledProvider();
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
            PersistenceAttemptTimeout = attempt,
            CheckpointAge = TimeSpan.FromMilliseconds(50),
        }, new EngineTestInputs());
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            var hold = Hold(provider, "a save");
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 10)).AsTask().WaitAsync(Bound);
            await hold.Started.WaitAsync(Bound);
            var clock = Stopwatch.StartNew();

            await master.CloseAsync().AsTask().WaitAsync(Bound);

            Assert.True(clock.Elapsed < attempt + Late, $"The close completed {clock.Elapsed} after it began.");
            Assert.InRange(await hold.Cancelled.WaitAsync(Bound), attempt / 2, attempt + Late);
        }
        finally
        {
            await master.DisposeAsync();
        }
    }

    // Fills the page of deleted IDs by a write batch of keys 1 to Page, then deletes the next four keys one at a time
    // while the budget is full, so that the next checkpoint reads them in one read. Returns every stored root ID
    // deleted.
    private static async Task<List<long>> DeleteFourUnlistedAsync(EngineDatabase master, ControlledProvider provider)
    {
        var deleted = new List<long>(await FillThePageAsync(master, provider));
        using (FillTheBudget(master))
        {
            deleted.AddRange(await DeleteEachAsync(master, provider, Page + 1, Page + 4));
        }

        Assert.NotNull(master.UnlistedSince);
        return deleted;
    }

    // Holds the first call of the kind named until its token is cancelled.
    private static HeldCall Hold(ControlledProvider provider, string held)
    {
        var hold = new HeldCall();
        switch (held)
        {
            case "the start of a read of the journal":
                provider.Reading = hold.CallAsync;
                break;
            case "the second entry of a read of the journal":
                var entries = 0;
                provider.ReadingEntry = cancellationToken =>
                    ++entries == 2 ? hold.CallAsync(cancellationToken) : Task.CompletedTask;
                break;
            case "a save":
                provider.Saving = (_, cancellationToken) => hold.CallAsync(cancellationToken);
                break;
            case "a move of the base":
                provider.Moving = hold.CallAsync;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(held));
        }

        return hold;
    }

    // The first call waits until its token is cancelled, and tells how long it waited; every later call passes at once.
    private sealed class HeldCall
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<TimeSpan> _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _calls;

        public Task Started => _started.Task;

        public Task<TimeSpan> Cancelled => _cancelled.Task;

        public async Task CallAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) != 1)
            {
                return;
            }

            var clock = Stopwatch.StartNew();
            _started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                _cancelled.SetResult(clock.Elapsed);
            }
        }
    }
}
