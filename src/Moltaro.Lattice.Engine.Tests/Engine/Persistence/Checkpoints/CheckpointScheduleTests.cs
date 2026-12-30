using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// The schedule of a checkpoint the worker starts, as PostgreSQL schedules its own: between two saves the
// checkpoint pauses only while the share of its work done is ahead of the share of CheckpointAge elapsed
// and of CheckpointJournalBytes written since it began; behind, it saves without pausing; a close ends its
// pause (docs/design/checkpoint-and-load.md, "Checkpoint"). Each save holds one root here, and the clock of
// the checkpoint moves only when the test moves it.
public sealed class CheckpointScheduleTests
{
    private static readonly TimeSpan Age = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task A_checkpoint_ahead_of_its_schedule_pauses_between_its_saves_and_goes_on_once_its_time_is_due()
    {
        var provider = new ControlledProvider();
        var moved = Moved(provider);
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, bytes: long.MaxValue);
        var napped = await StartOnAgeAsync(master, time);

        // One root of four saved, and no time or journal past the start: ahead, so it pauses.
        await napped.WaitAsync(Bound);
        Assert.Single(provider.Saves);
        Assert.Empty(provider.Moves);

        time.Advance(Age);
        time.DeliverDueTimers();
        await moved.WaitAsync(Bound);
        Assert.Equal([1UL], provider.Moves);
        Assert.Equal(4, provider.Saves.Count);
    }

    [Fact]
    public async Task A_checkpoint_behind_its_schedule_by_the_journal_written_since_it_began_saves_without_pausing()
    {
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider
        {
            Saving = async (saves, _) =>
            {
                if (saves == 0)
                {
                    saving.SetResult();
                    await release.Task;
                }
            },
        };
        var moved = Moved(provider);
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, bytes: 1);
        await InsertFourAsync(master);

        // While the first save is open, a write puts more than the size that starts a checkpoint into the
        // journal: the clock stands still, and the checkpoint is still behind.
        await saving.Task.WaitAsync(Bound);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(5, 4)).AsTask().WaitAsync(Bound);
        release.SetResult();

        await moved.WaitAsync(Bound);
        Assert.Equal(1UL, provider.Moves[0]);
        Assert.True(provider.Saves.Count >= 4);
    }

    [Fact]
    public async Task A_close_ends_the_pause_of_a_checkpoint_ahead_of_its_schedule_and_saves_the_rest()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var master = await OpenAsync(provider, time, bytes: long.MaxValue);
        var napped = await StartOnAgeAsync(master, time);
        await napped.WaitAsync(Bound);

        await master.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.Equal([1UL], provider.Moves);
        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(0, Assert.NotNull(reopened.Recovery).Entries);
        Assert.Equal(4, reopened.Set<PieceSchema.Piece>().Enumerate().Count());
    }

    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider, ControlledTime time, long bytes)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
            CheckpointJournalBytes = bytes,
            CheckpointAge = Age,
        }, new EngineTestInputs { CheckpointTime = time, CheckpointBatchRoots = 1 });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }

    // Four roots in one write batch, one journal entry.
    private static async Task InsertFourAsync(EngineDatabase master)
    {
        using var batch = master.CreateWriteBatch();
        for (var id = 1; id <= 4; id++)
        {
            batch.Insert(PieceSchema.Of(id, 4));
        }

        await batch.CommitAsync().AsTask().WaitAsync(Bound);
    }

    // Writes four roots, lets the change reach its age, and starts the checkpoint; the task ends once the
    // checkpoint arms the timer of a pause, the one timer due in a nap: the deadline of a save is due later.
    private static async Task<Task> StartOnAgeAsync(EngineDatabase master, ControlledTime time)
    {
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.OnNextTimer(armed.SetResult);
        await InsertFourAsync(master);
        await armed.Task.WaitAsync(Bound);

        time.Advance(Age);
        time.DeliverDueTimers();
        return Eventually.HoldsAsync(() => time.HasTimerDueIn(CheckpointSchedule.Nap), "The checkpoint did not pause.");
    }

    private static Task Moved(ControlledProvider provider)
    {
        var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Moved = () => moved.TrySetResult();
        return moved.Task;
    }
}
