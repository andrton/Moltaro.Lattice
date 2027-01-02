using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// A close beside a call for the base that never returns ends: it waits for the call in progress as long as the checkpoint
// would, for none given up, and does not begin another beside a store that has just been silent. The journal keeps what the
// base is missing.
public sealed class CloseBesideABaseCallTests
{
    public static TheoryData<BaseCallKindEnum> Kinds() => new(Enum.GetValues<BaseCallKindEnum>());

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_close_of_a_Ready_master_beside_a_call_for_the_base_that_never_returns_ends_within_two_attempts_and_loses_nothing(
        BaseCallKindEnum kind)
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var call = stalled.HoldNextBaseCall(kind);
        await stalled.ResultAsync(stalled.Insert(1));
        await call.BegunAsync();

        await CloseAsync(stalled);
        await ExpectClosedAsync(stalled, callsOut: 1);
        Assert.Equal(kind == BaseCallKindEnum.Save ? 0 : 1, stalled.Provider.Saves.Count);
        await ReturnAsync(call);
        await ExpectStoredAsync(stalled, 1);
    }

    // The master that ended lets its store go without waiting for the close, so that another one can open it.
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_Faulted_master_lets_its_store_go_beside_a_call_for_the_base_that_never_returns_and_its_close_ends_at_once(BaseCallKindEnum kind)
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var call = stalled.HoldNextBaseCall(kind);
        await stalled.ResultAsync(stalled.Insert(1));
        await call.BegunAsync();
        await stalled.LoseLeadershipAsync(id: 2);

        await stalled.PassAttemptsAsync(() => stalled.Provider.CloseCalls == 1, "The master that ended did not let its store go");
        await CloseAtOnceAsync(stalled);
        await ExpectClosedAsync(stalled, callsOut: 1);
        await ReturnAsync(call);
        await ExpectStoredAsync(stalled, 1, 2);
    }

    [Fact]
    public async Task A_close_while_two_saves_are_out_ends_at_once_and_begins_no_third()
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var first = stalled.HoldNextBaseCall(BaseCallKindEnum.Save);
        await stalled.ResultAsync(stalled.Insert(1));
        await stalled.FailCheckpointAsync(first, failures: 1);
        var second = stalled.HoldNextBaseCall(BaseCallKindEnum.Save);
        await stalled.PassCheckpointPauseAsync(failures: 1);
        await stalled.FailCheckpointAsync(second, failures: 2);

        await CloseAtOnceAsync(stalled);
        await ExpectClosedAsync(stalled, callsOut: 2);
        Assert.Empty(stalled.Provider.Saves);
        await ReturnAsync(first);
        await ReturnAsync(second);
        await ExpectStoredAsync(stalled, 1);
    }

    // No checkpoint was due before, so the save is that of the close alone.
    [Fact]
    public async Task A_close_whose_own_save_never_returns_ends_with_its_attempt()
    {
        await using var stalled = await OpenAsync(checkpointBytes: long.MaxValue);
        await stalled.ResultAsync(stalled.Insert(1));
        var save = stalled.HoldNextBaseCall(BaseCallKindEnum.Save);
        var closing = stalled.Master.CloseAsync().AsTask();
        await save.BegunAsync();
        stalled.Move(Attempt);
        Assert.Null(await Eventually.EndsAsync(closing));

        await ExpectClosedAsync(stalled, callsOut: 1);
        await ReturnAsync(save);
        await ExpectStoredAsync(stalled, 1);
    }

    // The checkpoint reads from the journal the delete whose ID the full budget left no room for.
    [Fact]
    public async Task A_close_beside_a_read_of_the_journal_that_never_returns_ends_within_two_attempts_and_loses_no_delete()
    {
        const long Deleted = UnsavedChanges.PageIds + 1;
        var provider = new ControlledProvider();
        var clock = new ControlledTime();
        await using var master = await UnlistedDeleteMaster.OpenAsync(provider, attempt: Attempt, time: clock, worker: true);
        await FillThePageAsync(master, provider);
        using (FillTheBudget(master))
        {
            await DeleteAsync(master, provider, Deleted, Deleted);
        }

        var before = (provider.Saves.Count, provider.Head.BaseSequence);
        var read = new StuckCall("a read of the journal", ignoresToken: true, BlockedThreadEnum.None);
        provider.Reading = cancellationToken =>
        {
            provider.Reading = null;
            return read.HoldAsync(cancellationToken);
        };
        try
        {
            // Once and no further: the attempt of the read lasts as long, and would end before the read has begun.
            var age = new LatticeDatabaseOptions().CheckpointAge;
            await Eventually.HoldsAsync(() => clock.HasTimerDueIn(age), () => $"No checkpoint waits for the age of the deletes. The clock: {clock.Describe()}.");
            clock.Advance(age);
            clock.DeliverDueTimers();
            await read.BegunAsync();
            var closing = master.CloseAsync().AsTask();
            await PassAsync(clock, Attempt, () => closing.IsCompleted,
                passed => $"The close waits for the read of the journal after {passed} attempts. The clock: {clock.Describe()}.");
            await closing.WaitAsync(Bound);

            Assert.Equal((1, 1), (provider.CloseCalls, provider.BaseCallsOut));
            Assert.Equal(before, (provider.Saves.Count, provider.Head.BaseSequence));
            await ReturnAsync(read);
        }
        finally
        {
            read.Return();
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Equal(Stored - Deleted, StoredKeys(reopened).Length);
    }

    // The store has just said nothing to a commit, and a save would cost the close another attempt.
    [Fact]
    public async Task A_close_that_gave_up_a_commit_does_not_save_the_base()
    {
        await using var stalled = await OpenAsync(checkpointBytes: long.MaxValue);
        await stalled.ResultAsync(stalled.Insert(1));
        var commit = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(2);
        await commit.BegunAsync();

        await ExpectNoSaveAtCloseAsync(stalled);
        await Eventually.EndsAsync(write);
        await ExpectStoredAsync(stalled, 1);
    }

    // The same of a check of the leadership. It comes before the change reaches the age at which a checkpoint is due.
    [Fact]
    public async Task A_close_that_gave_up_a_check_of_the_leadership_does_not_save_the_base()
    {
        await using var stalled = await OpenAsync(checks: true, interval: Step, checkpointBytes: long.MaxValue);
        await stalled.ResultAsync(stalled.Insert(1));
        var question = stalled.HoldNextQuestion();
        stalled.Move(Step);
        await question.BegunAsync();

        await ExpectNoSaveAtCloseAsync(stalled);
        await ExpectStoredAsync(stalled, 1);
    }

    // A lookup changes nothing, so the engine does not recover after it; given up during the close, it still ends the store: that
    // of a repeat, and that of a status request alone.
    [Theory]
    [InlineData(StoreCallKindEnum.RepeatLookup)]
    [InlineData(StoreCallKindEnum.StatusLookup)]
    public async Task A_close_that_gave_up_a_lookup_does_not_save_the_base(StoreCallKindEnum kind)
    {
        await using var stalled = await OpenAsync(checkpointBytes: long.MaxValue);
        await stalled.ResultAsync(stalled.Insert(1));
        var lookup = stalled.HoldNextLookup(kind.ToString());
        Task caller = kind == StoreCallKindEnum.RepeatLookup
            ? stalled.Pieces.InsertAsync(PieceSchema.Of(1, 4), stalled.Ids[0]).AsTask()
            : stalled.Master.GetOperationStatusAsync(stalled.Ids[0]).AsTask();
        await lookup.BegunAsync();

        await ExpectNoSaveAtCloseAsync(stalled);
        await Eventually.EndsAsync(caller);
        await ExpectStoredAsync(stalled, 1);
    }

    // The provider ends the removal by its token, certain that it removed nothing. The receipt expires by UTC, which brings no
    // checkpoint nearer.
    [Fact]
    public async Task A_close_during_which_a_removal_of_receipts_was_cut_does_not_save_the_base()
    {
        await using var stalled = await OpenAsync(checkpointBytes: long.MaxValue);
        await stalled.ResultAsync(stalled.Insert(1));
        stalled.Clock.AdjustUtc(new LatticeDatabaseOptions().OperationRetention + (3 * WriteCoordinator.GenerationDuration));
        var removal = stalled.Stuck("a removal of receipts", ignoresToken: false);
        stalled.Provider.Removing = (_, cancellationToken) => removal.HoldAsync(cancellationToken);
        var retirement = stalled.Master.RetireReceiptsAsync();
        await removal.BegunAsync();

        await ExpectNoSaveAtCloseAsync(stalled, returnsAtToken: true);
        await Eventually.EndsAsync(retirement);
        await ExpectStoredAsync(stalled, 1);
    }

    // A store that refuses a lookup has answered, so it is not silent, and the close leaves no journal to replay.
    [Fact]
    public async Task A_close_during_which_the_store_refused_a_lookup_saves_the_base()
    {
        await using var stalled = await OpenAsync(checkpointBytes: long.MaxValue);
        await stalled.ResultAsync(stalled.Insert(1));
        var lookup = stalled.HoldNextLookup("the lookup of a status");
        var status = stalled.Master.GetOperationStatusAsync(stalled.Ids[0]).AsTask();
        await lookup.BegunAsync();

        var closing = stalled.Master.CloseAsync().AsTask();
        lookup.Fail(new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the lookup."));
        Assert.Null(await Eventually.EndsAsync(closing));
        await Eventually.EndsAsync(status);
        Assert.Equal(1UL, stalled.Provider.Head.BaseSequence);
        await ExpectStoredAsync(stalled, 1);
    }

    // A call of the turn is out, and its attempt ends during the close. A save that begins all the same ends by its token.
    private static async Task ExpectNoSaveAtCloseAsync(StalledMaster stalled, bool returnsAtToken = false)
    {
        var save = stalled.HoldNextBaseCall(BaseCallKindEnum.Save, ignoresToken: false);
        var closing = stalled.Master.CloseAsync().AsTask();
        var decided = () => save.HasBegun || closing.IsCompleted;
        if (returnsAtToken)
        {
            // Its attempt alone: with one more the engine could give the call up before it hears the provider.
            stalled.Move(Attempt);
            await Eventually.HoldsAsync(decided, "The close waits although the call has returned.");
        }
        else
        {
            await stalled.PassAttemptsAsync(decided, "The close waits for the call");
        }

        Assert.False(save.HasBegun, "The close began a save after another call to the store had ended without an answer.");
        await closing.WaitAsync(Bound);
        Assert.Equal(returnsAtToken ? 0 : 1, stalled.Provider.CallsOut);
        Assert.Equal(0, stalled.Provider.BaseCallsOut);
    }

    // No time has to pass.
    private static async Task CloseAtOnceAsync(StalledMaster stalled)
    {
        var closing = stalled.Master.CloseAsync().AsTask();
        Assert.Null(await Eventually.EndsAsync(closing));
    }

    private static async Task CloseAsync(StalledMaster stalled)
    {
        var closing = stalled.Master.CloseAsync().AsTask();
        await stalled.PassAttemptsAsync(() => closing.IsCompleted, "The close waits for the call");
        await closing.WaitAsync(Bound);
    }

    private static async Task ExpectClosedAsync(StalledMaster stalled, int callsOut)
    {
        Assert.Equal(LatticeDatabaseStateEnum.Closed, stalled.Master.State);
        await Eventually.HoldsAsync(() => stalled.Provider.CloseCalls == 1, "The session was not closed.");
        Assert.Equal(callsOut, stalled.Provider.BaseCallsOut);
        stalled.ExpectOneCallAtATime();
    }

    // A master opened after it holds the entities given and no other.
    private static async Task ExpectStoredAsync(StalledMaster stalled, params long[] ids)
    {
        stalled.Provider.Committing = null;
        stalled.ReturnStore();
        await using var reopened = await DurableMaster.OpenAsync(stalled.Provider, stalled.Clock);
        Assert.Equal(ids, reopened.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order());
    }
}
