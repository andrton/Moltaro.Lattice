using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// When a Durable master starts a checkpoint on its own: on the size of the journal after its
// base or on the age of the oldest change missing from it, at once after a reopen that replayed
// a journal, again after a failure, and never past its close (LatticeDatabaseOptions).
public sealed class CheckpointTriggerTests
{
    [Fact]
    public async Task A_checkpoint_starts_once_the_journal_after_the_base_reaches_its_size()
    {
        var provider = new ControlledProvider();
        var moved = Signal(provider);
        await using var master = await LatticeDatabase.OpenAsync(Options(provider, bytes: 1, age: TimeSpan.FromDays(1)));
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));

        await moved.WaitAsync(Bound);
        Assert.Equal(1UL, provider.Moves[0]);
        Assert.Single(provider.Base);
    }

    [Fact]
    public async Task A_checkpoint_starts_once_the_oldest_change_missing_from_the_base_reaches_its_age()
    {
        var provider = new ControlledProvider();
        var moved = Signal(provider);
        var time = new ControlledTime();
        var master = EngineDatabase.Create(Options(provider, bytes: long.MaxValue, age: TimeSpan.FromMinutes(1)),
            new EngineTestInputs { CheckpointTime = time });
        await using (master)
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            time.OnNextTimer(armed.SetResult);
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);

            // The worker waits for the age of the change it was woken for.
            await armed.Task.WaitAsync(Bound);
            Assert.Empty(provider.Moves);
            time.Advance(TimeSpan.FromMinutes(1));
            time.DeliverDueTimers();

            await moved.WaitAsync(Bound);
            Assert.Equal([1UL], provider.Moves);
        }
    }

    [Fact]
    public async Task A_reopen_that_replayed_a_journal_after_the_base_starts_a_checkpoint_at_once()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
        }

        var moved = Signal(provider);
        await using var reopened = await LatticeDatabase.OpenAsync(Options(provider, bytes: long.MaxValue, age: TimeSpan.FromDays(1), schema: false));
        await moved.WaitAsync(Bound);
        Assert.Equal([1UL], provider.Moves);
        Assert.Single(provider.Base);
    }

    [Fact]
    public async Task A_failed_checkpoint_leaves_the_master_ready_and_is_started_again()
    {
        // Only the first save fails: a failed save is not counted among the saves.
        var attempts = 0;
        var provider = new ControlledProvider
        {
            Saving = (_, _) => Interlocked.Increment(ref attempts) == 1
                ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store went away.")
                : Task.CompletedTask,
        };
        var moved = Signal(provider);
        await using var master = await LatticeDatabase.OpenAsync(Options(provider, bytes: 1, age: TimeSpan.FromDays(1)));
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));

        await moved.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal([1UL], provider.Moves);
        Assert.Single(provider.Saves);
    }

    [Fact]
    public async Task A_close_waits_for_a_hung_save_up_to_the_attempt_timeout_and_then_leaves_the_position_and_the_journal()
    {
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider
        {
            Saving = async (_, token) =>
            {
                saving.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            },
        };
        var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
            CheckpointJournalBytes = 1,
            CheckpointAge = TimeSpan.FromDays(1),
            PersistenceAttemptTimeout = TimeSpan.FromMilliseconds(200),
        });
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
        await saving.Task.WaitAsync(Bound);

        await master.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(1, provider.CloseCalls);
        Assert.Empty(provider.Moves);
        Assert.Empty(provider.Base);
        Assert.Single(provider.Journal);
    }

    private static LatticeDatabaseOptions Options(ControlledProvider provider, long bytes, TimeSpan age, bool schema = true) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = provider,
        Schema = schema ? PieceSchema.Schema : null,
        OpenTimeout = Bound,
        CheckpointJournalBytes = bytes,
        CheckpointAge = age,
    };

    private static Task Signal(ControlledProvider provider)
    {
        var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Moved = () => moved.TrySetResult();
        return moved.Task;
    }
}
