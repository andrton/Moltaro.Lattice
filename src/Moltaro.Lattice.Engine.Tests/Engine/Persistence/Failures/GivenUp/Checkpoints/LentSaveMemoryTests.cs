using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// What a save was given stays lent to it until it returns, whatever becomes of its checkpoint and of the master meanwhile
// (ILatticePersistenceSession). Nothing of it is changed, used again or given back to the budget before.
public sealed class LentSaveMemoryTests
{
    // Larger than what else a checkpoint charges.
    private const int Data = 256 * 1024;

    [Theory]
    [InlineData(SaveAfterwardsEnum.SavedAgain)]
    [InlineData(SaveAfterwardsEnum.Faulted)]
    [InlineData(SaveAfterwardsEnum.Closed)]
    public async Task Every_byte_given_to_a_save_is_as_it_was_until_the_call_returns(SaveAfterwardsEnum afterwards)
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var (save, loan) = await HoldSaveAsync(stalled);
        await BringAboutAsync(stalled, save, afterwards);

        // The master, or another one of the process, goes on, and takes and saves memory of its own.
        await using var other = await OpenAsync(checkpointBytes: 1);
        var user = afterwards == SaveAfterwardsEnum.SavedAgain ? stalled : other;
        for (var id = 10; id < 20; id++)
        {
            await user.ResultAsync(user.Pieces.InsertAsync(PieceSchema.Patterned(id, Data)).AsTask());
        }

        await Eventually.HoldsAsync(() => user.Provider.Head.BaseSequence == user.Master.Position.Sequence, "The writes behind the save were not saved.");
        Assert.Equal(1, stalled.Provider.BaseCallsOut);
        loan.ExpectIntact($"before the call returned: {afterwards}");
        await ReturnAsync(save);
        Assert.Equal(0, stalled.Provider.BaseCallsOut);
    }

    [Theory]
    [InlineData(SaveAfterwardsEnum.SavedAgain)]
    [InlineData(SaveAfterwardsEnum.Faulted)]
    public async Task The_charge_of_what_was_given_to_a_save_is_back_once_the_call_has_returned_and_not_before(SaveAfterwardsEnum afterwards)
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var (save, loan) = await HoldSaveAsync(stalled);
        await BringAboutAsync(stalled, save, afterwards);

        var charged = stalled.Master.Budget.Charged;
        await ReturnAsync(save);
        await Eventually.HoldsAsync(() => stalled.Master.Budget.Charged <= charged - loan.ImagesLength,
            () => $"The save returned, and the master holds {stalled.Master.Budget.Charged} bytes after {charged}: the {loan.ImagesLength} bytes of its images were given back before, or never.");
    }

    // The close clears the charge. What the save was lent stays in memory beyond it
    // (Every_byte_given_to_a_save_is_as_it_was_until_the_call_returns).
    [Fact]
    public async Task A_save_that_returns_after_the_close_changes_nothing_of_the_closed_budget()
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var (save, _) = await HoldSaveAsync(stalled);
        await BringAboutAsync(stalled, save, SaveAfterwardsEnum.Closed);
        Assert.Equal(0, stalled.Master.Budget.Charged);

        await ReturnAsync(save);
        Assert.Equal(0, stalled.Provider.BaseCallsOut);
        Assert.Equal(0, stalled.Master.Budget.Charged);
    }

    // A save of one deleted root and one new one that does not return.
    private static async Task<(StuckCall Save, SaveLoan Loan)> HoldSaveAsync(StalledMaster stalled)
    {
        await stalled.ResultAsync(stalled.Insert(1));
        await Eventually.HoldsAsync(() => stalled.Provider.Head.BaseSequence == 1, "The first write was not saved.");
        var save = stalled.HoldNextBaseCall(BaseCallKindEnum.Save);
        var batch = stalled.Master.CreateWriteBatch();
        batch.Delete("Piece", 1L);
        batch.Insert(PieceSchema.Patterned(2, Data));
        await stalled.ResultAsync(batch.CommitAsync().AsTask());
        await save.BegunAsync();
        var loan = new SaveLoan(stalled.Provider);
        Assert.Equal((1, 1), (loan.Removed, loan.Roots));
        Assert.True(loan.ImagesLength >= Data, $"The save was given only {loan.ImagesLength} bytes of images.");
        return (save, loan);
    }

    private static async Task BringAboutAsync(StalledMaster stalled, StuckCall save, SaveAfterwardsEnum afterwards)
    {
        switch (afterwards)
        {
            case SaveAfterwardsEnum.SavedAgain:
                await stalled.FailCheckpointAsync(save, failures: 1);
                await stalled.PassCheckpointPauseAsync(failures: 1);
                await stalled.CheckpointFailuresAsync(0, "once the next checkpoint was due");
                break;

            case SaveAfterwardsEnum.Faulted:
                await stalled.LoseLeadershipAsync(id: 3);
                await stalled.PassAttemptsAsync(() => stalled.Provider.CloseCalls == 1, "The master that ended did not let its store go");
                break;

            default:
                var closing = stalled.Master.CloseAsync().AsTask();
                await stalled.PassAttemptsAsync(() => closing.IsCompleted, "The close waits for the save");
                await closing.WaitAsync(Bound);
                break;
        }
    }
}
