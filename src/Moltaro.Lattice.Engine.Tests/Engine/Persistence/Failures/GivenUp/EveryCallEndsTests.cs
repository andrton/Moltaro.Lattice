using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// Every call of the engine in its turn of the store has an end that the engine keeps itself. One to which nothing is lent
// ends by its token, one attempt after it began; a provider that breaks that duty is waited for one more attempt and no
// longer. Then the turn is free, and what waited behind the call goes on. The commit of a group is in HangingCommitTests,
// the check of the leadership in IdleMasterTests.
public sealed class EveryCallEndsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true, Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_lookup_that_settles_a_group_and_does_not_return_is_made_again_and_the_group_is_published(bool ignoresToken)
    {
        await using var stalled = await OpenAsync();
        var lookup = stalled.Stuck("the lookup that settles the group", ignoresToken);
        stalled.LoseNextAnswer();
        stalled.Provider.LookingUp = HoldOnce(stalled, lookup);
        var write = stalled.Insert(1);
        await lookup.BegunAsync();

        var arms = stalled.Clock.ArmCount;
        await PassAsync(stalled, ignoresToken);
        await stalled.DriveAsync(arms, () => write.IsCompleted, "The group was not settled.");
        Assert.Equal(1UL, (await write).Position.Sequence);
        Assert.Equal([stalled.Ids[0], stalled.Ids[0]], stalled.Provider.Lookups);
        await ExpectGoesOnAsync(stalled, ignoresToken, id: 2, position: 2);
    }

    // As a query that the store refused: nothing of the repeat was executed, and it can be made again.
    [Theory]
    [InlineData(false)]
    [InlineData(true, Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_lookup_for_a_repeat_that_does_not_return_ends_the_repeat_with_Unavailable_and_the_master_goes_on(bool ignoresToken)
    {
        await using var stalled = await OpenAsync();
        var original = await stalled.Insert(1).WaitAsync(Bound);
        var lookup = stalled.Stuck("the lookup of the repeat", ignoresToken);
        stalled.Provider.LookingUp = HoldOnce(stalled, lookup);
        var repeat = stalled.Pieces.InsertAsync(PieceSchema.Of(1, 4), original.OperationId).AsTask();
        await lookup.BegunAsync();

        await PassAsync(stalled, ignoresToken);
        await FailureAsync(repeat, LatticeErrorEnum.Unavailable, original.OperationId);
        Assert.Equal(original, await stalled.Pieces.InsertAsync(PieceSchema.Of(1, 4), original.OperationId).AsTask().WaitAsync(Bound));
        await ExpectGoesOnAsync(stalled, ignoresToken, id: 2, position: 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true, Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_lookup_for_a_status_that_does_not_return_leaves_the_status_Unknown_at_its_own_deadline_and_the_master_goes_on(bool ignoresToken)
    {
        await using var stalled = await OpenAsync();
        var original = await stalled.Insert(1).WaitAsync(Bound);
        var lookup = stalled.Stuck("the lookup of the status", ignoresToken);
        stalled.Provider.LookingUp = HoldOnce(stalled, lookup);
        var status = stalled.Master.GetOperationStatusAsync(original.OperationId).AsTask();
        await lookup.BegunAsync();
        var write = stalled.Insert(2);

        stalled.Move(Attempt);
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await stalled.ResultAsync(status)).State);
        if (ignoresToken)
        {
            await stalled.PassOneMoreAttemptAsync();
        }

        Assert.Equal(2UL, (await stalled.ResultAsync(write)).Position.Sequence);
        Assert.Equal(original, (await stalled.Master.GetOperationStatusAsync(original.OperationId).AsTask().WaitAsync(Bound)).Result);
        await ExpectGoesOnAsync(stalled, ignoresToken, id: 3, position: 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true, Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_question_of_a_recovery_that_does_not_return_is_asked_again_and_the_group_is_published(bool ignoresToken)
    {
        await using var stalled = await OpenAsync();
        var question = stalled.Stuck("the question whether the master leads", ignoresToken);
        stalled.LoseNextAnswer();
        stalled.Provider.Confirming = async cancellationToken =>
        {
            stalled.ReturnStore();
            await question.HoldAsync(cancellationToken);
            return true;
        };
        var write = stalled.Insert(1);
        await question.BegunAsync();

        var arms = stalled.Clock.ArmCount;
        await PassAsync(stalled, ignoresToken);
        await stalled.DriveAsync(arms, () => write.IsCompleted, "The group was not settled.");
        Assert.Equal(1UL, (await write).Position.Sequence);
        Assert.Equal(2, stalled.Provider.Confirmations);
        await ExpectGoesOnAsync(stalled, ignoresToken, id: 2, position: 2);
    }

    // The receipts stay for the next retirement.
    [Theory]
    [InlineData(false)]
    [InlineData(true, Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_removal_of_receipts_that_does_not_return_ends_the_retirement_and_the_next_one_removes_them(bool ignoresToken)
    {
        await using var stalled = await OpenAsync();
        await stalled.Insert(1).WaitAsync(Bound);
        stalled.Clock.Advance(new LatticeDatabaseOptions().OperationRetention + (3 * WriteCoordinator.GenerationDuration));
        var removal = stalled.Stuck("the removal of receipts", ignoresToken);
        stalled.Provider.Removing = (_, cancellationToken) =>
        {
            stalled.Provider.Removing = null;
            return removal.HoldAsync(cancellationToken);
        };
        var retirement = stalled.Master.RetireReceiptsAsync();
        await removal.BegunAsync();
        var write = stalled.Insert(2);

        await PassAsync(stalled, ignoresToken);
        Assert.NotNull(await Eventually.EndsAsync(retirement));
        Assert.Equal(2UL, (await stalled.ResultAsync(write)).Position.Sequence);
        await stalled.Master.RetireReceiptsAsync().WaitAsync(Bound);
        Assert.DoesNotContain(stalled.Ids[0], stalled.Provider.Receipts.Keys);
        await ExpectGoesOnAsync(stalled, ignoresToken, id: 3, position: 3);
    }

    // A commit without operations is sent again: it only replaces the admission state.
    [Theory]
    [InlineData(false)]
    [InlineData(true, Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_rotation_of_the_generation_that_does_not_return_is_given_up_as_a_commit_and_sent_again(bool ignoresToken)
    {
        await using var stalled = await OpenAsync();
        var before = (await stalled.Insert(1).WaitAsync(Bound)).OperationId.Generation;
        var rotation = stalled.Stuck("the commit of the rotation", ignoresToken);
        stalled.Provider.Committing = cancellationToken =>
        {
            stalled.Provider.Committing = null;
            return rotation.HoldAsync(cancellationToken);
        };
        stalled.Move(WriteCoordinator.GenerationDuration);
        await rotation.BegunAsync();
        var write = stalled.Insert(2);

        stalled.Move(Attempt);
        var result = await stalled.ResultAsync(write);
        Assert.Equal((2UL, before + 1), (result.Position.Sequence, result.OperationId.Generation));
        Assert.Empty(stalled.Provider.Lookups);
        await ExpectGoesOnAsync(stalled, ignoresToken, id: 3, position: 3);
    }

    // The call begins, and once its token has fired the engine waits for it no longer than the provider makes necessary.
    private static async Task PassAsync(StalledMaster stalled, bool ignoresToken)
    {
        stalled.Move(Attempt);
        if (ignoresToken)
        {
            await stalled.PassOneMoreAttemptAsync();
        }
    }

    private static async Task ExpectGoesOnAsync(StalledMaster stalled, bool ignoresToken, long id, ulong position)
    {
        await stalled.GoesOnAsync(id, position);
        await stalled.ReturnedAsync(but: ignoresToken ? 1 : 0);
    }

    private static Func<CancellationToken, Task> HoldOnce(StalledMaster stalled, StuckCall lookup) => cancellationToken =>
    {
        stalled.Provider.LookingUp = null;
        return lookup.HoldAsync(cancellationToken);
    };
}
