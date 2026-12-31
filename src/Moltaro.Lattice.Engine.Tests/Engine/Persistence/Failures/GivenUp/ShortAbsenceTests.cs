using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// An absence of the store that ends inside PersistenceRecoveryTimeout is ridden out, also when it ends just before the
// window does, when the call it stalled never returns, and when the store is away again and again. The writes of that time
// complete, only later.
public sealed class ShortAbsenceTests
{
    private const int Absences = 3;

    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_store_that_is_back_just_before_the_window_ends_again_and_again_costs_no_write_and_leaves_the_master_Ready(bool arrived)
    {
        await using var stalled = await OpenAsync();
        for (var absence = 1; absence <= Absences; absence++)
        {
            var call = stalled.HoldNextCommit(arrived);
            stalled.TakeStoreAway();
            var write = stalled.Insert(absence);
            var asked = stalled.Asked;
            await stalled.GiveUpAsync(call);
            await stalled.AskedAsync(asked, "once the commit was given up");
            await stalled.PausesAsync();

            stalled.ReturnStore();
            stalled.Move(Recovery - Tick);
            Assert.Equal((ulong)absence, (await stalled.ResultAsync(write)).Position.Sequence);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);

            // The rotation of the generation came due meanwhile and is made before the next absence.
            await stalled.WaitsAsync();
        }

        await stalled.ReturnedAsync(but: Absences);
        await stalled.GoesOnAsync(Absences + 1, position: Absences + 1);
        Assert.Equal(stalled.Ids, stalled.Provider.Journal.Select(entry => entry.OperationId));
    }

    // Nobody writes, and the stalled call is the check of the leadership.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task An_idle_master_whose_store_is_back_just_before_the_window_ends_again_and_again_stays_Ready()
    {
        await using var stalled = await OpenAsync(checks: true);
        for (var absence = 1; absence <= Absences; absence++)
        {
            stalled.TakeStoreAway();
            var question = stalled.HoldNextQuestion("the check of the leadership");
            var asked = stalled.Asked;
            stalled.Move(Interval);
            await question.BegunAsync();
            var arms = stalled.Clock.ArmCount;
            stalled.Move(Attempt);
            await stalled.WindowBeginsAsync();
            await stalled.PassOneMoreAttemptAsync();
            var moved = Attempt + await stalled.DriveAsync(arms, () => stalled.Asked > asked, "The master did not ask its store again.");
            await stalled.PausesAsync();

            var confirmed = stalled.Provider.Confirmations;
            stalled.ReturnStore();
            stalled.Move(Recovery - Tick - moved);
            await Eventually.HoldsAsync(() => stalled.Provider.Confirmations > confirmed, "The master did not ask the store that is back.");
            await stalled.WaitsAsync();
            Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);

            // The next round begins with a whole interval.
            await Eventually.HoldsAsync(() => stalled.Clock.HasTimerDueIn(Interval), "The master does not wait for its next check.");
        }

        await stalled.ReturnedAsync(but: Absences);
        await stalled.GoesOnAsync(1, position: 1);
    }
}
