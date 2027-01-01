using System.Diagnostics;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Breaker;

// Each attempt of a checkpoint on the store, a read of the journal, a save or the move of the base, has a deadline of
// PersistenceAttemptTimeout on the checkpoint's clock, which the caller's token ends too (SessionCall).
// These probes run on the system clock, as an instance runs without test inputs: the deadline ends a held attempt, not
// before its time, and the close or the caller ends one whose deadline lies beyond the bound of the test. The test
// store holds the attempt given until its token is cancelled.
public sealed class AttemptDeadlineProbes
{
    private const long Page = UnsavedChanges.PageIds;

    private static readonly TimeSpan Attempt = TimeSpan.FromMilliseconds(400);

    // A timer of the system is due by a clock that advances in ticks of up to 15.6 ms on Windows, so it may end its
    // wait up to one tick before a Stopwatch has measured its due time.
    private static readonly TimeSpan TimerTick = TimeSpan.FromMilliseconds(16);

    [Theory]
    [InlineData("the start of a read of the journal")]
    [InlineData("the second entry of a read of the journal")]
    [InlineData("a save")]
    public async Task An_attempt_held_past_the_attempt_timeout_on_the_system_clock_is_cancelled_at_its_deadline_and_leaves_the_base_UnlistedSince_and_the_rows_as_before(string held)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: Attempt);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        var since = master.UnlistedSince;
        var based = provider.Head.BaseSequence;
        var saves = provider.Saves.Count;
        var moves = provider.Moves.Count;
        var hold = Hold(provider, held);
        var start = Stopwatch.GetTimestamp();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.CheckpointAsync().WaitAsync(Bound));

        Assert.InRange(Stopwatch.GetElapsedTime(start, await hold.Cancelled.WaitAsync(Bound)), Attempt - TimerTick, Bound);
        Assert.Equal(based, provider.Head.BaseSequence);
        Assert.Equal(saves, provider.Saves.Count);
        Assert.Equal(moves, provider.Moves.Count);
        Assert.Equal(since, master.UnlistedSince);
        Assert.Equal(deleted.Count, RowsOf(provider, deleted));
    }

    // Every save has committed when the move is held, so the rows are removed and UnlistedSince is taken; the base
    // stays where it was until the next checkpoint moves it.
    [Fact]
    public async Task A_move_of_the_base_held_past_the_attempt_timeout_on_the_system_clock_is_cancelled_at_its_deadline_and_the_next_checkpoint_moves_the_base_and_loses_no_delete()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: Attempt);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        var based = provider.Head.BaseSequence;
        var moves = provider.Moves.Count;
        var hold = Hold(provider, "a move of the base");
        var start = Stopwatch.GetTimestamp();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.CheckpointAsync().WaitAsync(Bound));

        Assert.InRange(Stopwatch.GetElapsedTime(start, await hold.Cancelled.WaitAsync(Bound)), Attempt - TimerTick, Bound);
        Assert.Equal(based, provider.Head.BaseSequence);
        Assert.Equal(moves, provider.Moves.Count);

        var saved = await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Equal(saved.Position, provider.Head.BaseSequence);
        Assert.Null(master.UnlistedSince);
        Assert.Equal(0, RowsOf(provider, deleted));
    }

    // The deadline of the attempt lies beyond the bound of the test, so only the close can end the attempt within it.
    [Theory]
    [InlineData("the start of a read of the journal")]
    [InlineData("the second entry of a read of the journal")]
    [InlineData("a save")]
    [InlineData("a move of the base")]
    public async Task The_close_of_the_master_during_a_held_attempt_of_a_checkpoint_cancels_the_attempt_at_once_and_completes(string held)
    {
        var provider = new ControlledProvider();
        var master = await OpenAsync(provider, attempt: ReplicationNodes.BeyondTheBound);
        try
        {
            await DeleteFourUnlistedAsync(master, provider);
            var hold = Hold(provider, held);
            var checkpoint = master.CheckpointAsync();
            await hold.Started.WaitAsync(Bound);

            var closing = master.CloseAsync().AsTask();

            await hold.Cancelled.WaitAsync(Bound);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checkpoint.WaitAsync(Bound));
            await closing.WaitAsync(Bound);
        }
        finally
        {
            await master.DisposeAsync();
        }
    }

    // As above: only the caller's token can end the read within the bound of the test.
    [Fact]
    public async Task A_caller_that_cancels_a_checkpoint_during_a_held_read_of_the_journal_cancels_the_read_at_once_and_the_next_checkpoint_removes_the_rows()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: ReplicationNodes.BeyondTheBound);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        var since = master.UnlistedSince;
        var hold = Hold(provider, "the second entry of a read of the journal");
        using var caller = new CancellationTokenSource();
        var checkpoint = master.CheckpointAsync(caller.Token);
        await hold.Started.WaitAsync(Bound);

        await caller.CancelAsync();

        await hold.Cancelled.WaitAsync(Bound);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checkpoint.WaitAsync(Bound));
        Assert.Equal(since, master.UnlistedSince);
        Assert.Equal(deleted.Count, RowsOf(provider, deleted));

        await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Null(master.UnlistedSince);
        Assert.Equal(0, RowsOf(provider, deleted));
    }

    // The checkpoint the worker runs on its own is not the caller's: the close lets it end, so a held attempt ends at its
    // deadline, and the close does not save again after a checkpoint that failed during it. The worker begins its
    // checkpoint after the write, so the time is measured from before the write.
    [Fact]
    public async Task The_close_of_a_master_whose_worker_holds_an_attempt_completes_once_the_attempt_ends_at_its_deadline_on_the_system_clock()
    {
        var provider = new ControlledProvider();
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
            PersistenceAttemptTimeout = Attempt,
            CheckpointAge = TimeSpan.FromMilliseconds(50),
        }, new EngineTestInputs());
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            var hold = Hold(provider, "a save");
            var start = Stopwatch.GetTimestamp();
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 10)).AsTask().WaitAsync(Bound);
            await hold.Started.WaitAsync(Bound);

            await master.CloseAsync().AsTask().WaitAsync(Bound);
            var closed = Stopwatch.GetElapsedTime(start);

            // Each against the deadline and not against the other: the save is given up when its token fires, and what hangs on
            // the token runs on another thread, so the close can be ahead of it. The session itself was closed after the token
            // had fired: the provider looks at the token.
            var cancelled = Stopwatch.GetElapsedTime(start, await hold.Cancelled.WaitAsync(Bound));
            Assert.InRange(cancelled, Attempt - TimerTick, Bound);
            Assert.InRange(closed, Attempt - TimerTick, Bound);
            Assert.False(provider.CalledBesideAnother, "The session was closed beside a save whose token had not fired.");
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

    // The first call waits until its token is cancelled, and tells the Stopwatch timestamp at which it was; every later
    // call passes at once.
    private sealed class HeldCall
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<long> _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _calls;

        public Task Started => _started.Task;

        public Task<long> Cancelled => _cancelled.Task;

        public async Task CallAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) != 1)
            {
                return;
            }

            _started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                _cancelled.SetResult(Stopwatch.GetTimestamp());
            }
        }
    }
}
