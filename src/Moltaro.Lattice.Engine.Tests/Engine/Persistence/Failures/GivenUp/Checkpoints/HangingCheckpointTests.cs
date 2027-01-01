using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// A call of a checkpoint that does not return fails its checkpoint and nothing else. It counts in CheckpointFailures, writes
// go on beside it, and the next checkpoint saves what it left (docs/design/checkpoint-and-load.md, "Checkpoint").
public sealed class HangingCheckpointTests
{
    public static TheoryData<BaseCallKindEnum, bool> Calls()
    {
        var calls = new TheoryData<BaseCallKindEnum, bool>();
        foreach (var kind in Enum.GetValues<BaseCallKindEnum>())
        {
            calls.Add(kind, false);
            calls.Add(kind, true);
        }

        return calls;
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_save_or_a_move_that_does_not_return_counts_as_one_failed_checkpoint_writes_go_on_and_the_next_one_saves_everything(
        BaseCallKindEnum kind, bool ignoresToken)
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var call = stalled.HoldNextBaseCall(kind, ignoresToken);
        await stalled.ResultAsync(stalled.Insert(1));
        await stalled.FailCheckpointAsync(call, failures: 1);

        await stalled.GoesOnAsync(id: 2, position: 2);
        await stalled.PassCheckpointPauseAsync(failures: 1);
        await stalled.CheckpointFailuresAsync(0, "once the next checkpoint was due");

        Assert.Equal(2UL, stalled.Provider.Head.BaseSequence);
        Assert.Equal(2, stalled.Provider.Base.Count);
        Assert.Equal(ignoresToken ? 1 : 0, stalled.Provider.BaseCallsOut);
        await stalled.GoesOnAsync(id: 3, position: 3);
    }

    // The checkpoint reads from the journal the deletes whose IDs the full budget left no room for. The call that is out holds
    // the enumeration, which ends once its step does.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_read_of_the_journal_that_does_not_return_fails_its_checkpoint_and_the_next_one_removes_the_rows(bool midway, bool ignoresToken)
    {
        const long Page = UnsavedChanges.PageIds;
        var provider = new ControlledProvider();
        var clock = new ControlledTime();
        await using var master = await UnlistedDeleteMaster.OpenAsync(provider, attempt: Attempt, time: clock);
        var deleted = new List<long>(await FillThePageAsync(master, provider));
        using (FillTheBudget(master))
        {
            deleted.AddRange(await DeleteEachAsync(master, provider, Page + 1, Page + 4));
        }

        var since = Assert.NotNull(master.UnlistedSince);
        var based = provider.Head.BaseSequence;
        var read = new StuckCall(midway ? "the second entry of a read of the journal" : "a read of the journal", ignoresToken, BlockedThreadEnum.None);
        var entries = 0;
        provider.Reading = midway ? null : HoldAsync;
        provider.ReadingEntry = cancellationToken => midway && ++entries == 2 ? HoldAsync(cancellationToken) : Task.CompletedTask;
        try
        {
            var checkpoint = master.CheckpointAsync();
            await read.BegunAsync();
            for (var attempts = 0; attempts < 2 && !checkpoint.IsCompleted; attempts++)
            {
                await Eventually.HoldsAsync(() => checkpoint.IsCompleted || clock.HasTimerDueIn(Attempt),
                    () => $"The checkpoint waits for its read of the journal after {attempts} attempts. The clock: {clock.Describe()}.");
                clock.Advance(Attempt);
                clock.DeliverDueTimers();
            }

            Assert.NotNull(await Eventually.EndsAsync(checkpoint));
            Assert.Equal((since, based), (master.UnlistedSince, provider.Head.BaseSequence));
            Assert.Equal(deleted.Count, RowsOf(provider, deleted));
            Assert.Equal(ignoresToken ? 1 : 0, provider.BaseCallsOut);

            Assert.Null(await Eventually.EndsAsync(master.CheckpointAsync()));
            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));

            // Nobody waits for the step any more, and still somebody leaves the enumeration.
            await ReturnAsync(read);
            await Eventually.HoldsAsync(() => provider.BaseCallsOut == 0, "The read of the journal that was given up was never left.");
            Assert.False(provider.CalledBesideAnother, "A call was made beside one whose token had not fired.");
        }
        finally
        {
            read.Return();
        }

        Task HoldAsync(CancellationToken cancellationToken)
        {
            (provider.Reading, provider.ReadingEntry) = (null, null);
            return read.HoldAsync(cancellationToken);
        }
    }
}
