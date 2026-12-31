using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A master that nobody writes to learns of the silence of its store by the check of its leadership. The window of that
// check begins when the attempt of its first question ends, as that of a commit does, neither with the question nor when
// the provider returns. So the master ends at most one LeadershipCheckInterval later than one that commits.
public sealed class IdleMasterTests
{
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_idle_master_whose_store_falls_silent_is_Faulted_one_interval_an_attempt_and_a_recovery_wait_after_it_last_had_the_store(
        bool neverReturns)
    {
        await using var stalled = await OpenAsync(checks: true);
        Assert.Equal(TimeSpan.FromSeconds(40), Interval + Attempt + Recovery);

        // The store falls silent just after the master had it, the worst moment of the interval.
        var question = stalled.Stuck("the check of the leadership", ignoresToken: neverReturns);
        stalled.Provider.Confirming = async cancellationToken =>
        {
            stalled.TakeStoreAway();
            await question.HoldAsync(cancellationToken);
            return true;
        };
        stalled.Move(Interval);
        await question.BegunAsync();

        // The attempt of the question ends, and with it begins the window. A provider that does not return then is waited
        // for one more attempt, inside the window.
        var moved = TimeSpan.Zero;
        var arms = stalled.Clock.ArmCount;
        stalled.Move(Attempt);
        await stalled.WindowBeginsAsync();
        if (neverReturns)
        {
            await stalled.PassOneMoreAttemptAsync();
            moved = Attempt;
        }

        moved += await stalled.DriveAsync(arms, () => stalled.Asked > 0, "The master did not ask its store again.");
        await stalled.MoveInsideWindowAsync(Recovery - Tick - moved);

        stalled.Move(Tick);
        await stalled.FaultsAsync("at the end of its window");
        Assert.Equal(neverReturns ? 1 : 0, stalled.Provider.CallsOut);
        Assert.Empty(stalled.Provider.Commits);
        stalled.ExpectOneCallAtATime();
    }

    // What the check costs a write: the turn is held for the question and for nothing longer.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_check_of_the_leadership_that_never_returns_is_given_up_and_the_write_that_waited_behind_it_commits()
    {
        await using var stalled = await OpenAsync(checks: true);
        var question = stalled.Stuck("the check of the leadership");
        stalled.Provider.Confirming = async cancellationToken =>
        {
            stalled.ReturnStore();
            await question.HoldAsync(cancellationToken);
            return true;
        };
        stalled.Move(Interval);
        await question.BegunAsync();
        var write = stalled.Insert(1);

        var arms = stalled.Clock.ArmCount;
        stalled.Move(Attempt);
        await stalled.PassOneMoreAttemptAsync();
        await stalled.DriveAsync(arms, () => write.IsCompleted, "The write behind the check did not commit.");
        Assert.Equal(1UL, (await stalled.ResultAsync(write)).Position.Sequence);
        Assert.Equal(1, stalled.Provider.CallsOut);
        await stalled.GoesOnAsync(2, position: 2);
    }
}
