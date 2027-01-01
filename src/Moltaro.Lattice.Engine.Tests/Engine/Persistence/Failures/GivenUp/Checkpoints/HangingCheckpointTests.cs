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
        if (!ignoresToken && kind is BaseCallKindEnum.Save or BaseCallKindEnum.ArrivedSave)
        {
            // The engine gives a save up as its token fires, and does not wait until the provider has returned from it.
            await Eventually.HoldsAsync(() => stalled.Provider.BaseCallsOut == 0, "The provider did not return from the save at its token.");
        }

        Assert.Equal(ignoresToken ? 1 : 0, stalled.Provider.BaseCallsOut);
        await stalled.GoesOnAsync(id: 3, position: 3);
    }

    // Each checkpoint here saved with success before its move did not return. What the move ends with later is no other failure.
    [Fact]
    public async Task A_checkpoint_that_failed_counts_once_however_many_calls_it_made_and_whatever_the_one_given_up_ends_with()
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var first = stalled.HoldNextBaseCall(BaseCallKindEnum.Move);
        await stalled.ResultAsync(stalled.Insert(1));
        await stalled.FailCheckpointAsync(first, failures: 1);
        Assert.Single(stalled.Provider.Saves);

        await OwnThread.Run(() => first.Fail(new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the move.")));
        Assert.Equal(0, stalled.Provider.BaseCallsOut);
        await stalled.GoesOnAsync(id: 2, position: 2);
        Assert.Equal(1, stalled.Master.GetLocalStatus().CheckpointFailures);

        var second = stalled.HoldNextBaseCall(BaseCallKindEnum.Move);
        await stalled.PassCheckpointPauseAsync(failures: 1);
        await stalled.FailCheckpointAsync(second, failures: 2);
        Assert.Equal(2, stalled.Provider.Saves.Count);
        await ReturnAsync(second);
        await stalled.GoesOnAsync(id: 3, position: 3);
        Assert.Equal(2, stalled.Master.GetLocalStatus().CheckpointFailures);

        await stalled.PassCheckpointPauseAsync(failures: 2);
        await stalled.CheckpointFailuresAsync(0, "once the next checkpoint was due");
        Assert.Equal(3UL, stalled.Provider.Head.BaseSequence);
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
            await PassAsync(clock, Attempt, () => checkpoint.IsCompleted,
                passed => $"The checkpoint waits for its read of the journal after {passed} attempts. The clock: {clock.Describe()}.", read.MostAttempts);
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
