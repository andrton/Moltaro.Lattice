using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A master that nobody writes to learns of the silence of its store by the check of its leadership. The window of that
// check begins when the attempt of its first question ends, as that of a commit does, neither with the question nor when
// the provider returns. So the master ends at most one LeadershipCheckInterval later than one that commits.
public sealed class IdleMasterTests
{
    // 40 seconds by default. A provider that also ignores the token of the last question of the window makes it 45: the engine
    // waits one more attempt for a call whose token has fired before it goes on (UnreachableStoreTests).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_idle_master_whose_store_falls_silent_is_Faulted_one_interval_an_attempt_and_a_recovery_wait_after_it_last_had_the_store(
        bool neverReturns)
    {
        await using var stalled = await OpenAsync(checks: true);
        Assert.Equal(TimeSpan.FromSeconds(40), Interval + Attempt + Recovery);

        // The store falls silent just after the master had it, the worst moment of the interval.
        stalled.TakeStoreAway();
        var question = stalled.HoldNextQuestion("the check of the leadership", ignoresToken: neverReturns);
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
        await stalled.ReturnedAsync(but: neverReturns ? 1 : 0);
        Assert.Empty(stalled.Provider.Commits);
        stalled.ExpectOneCallAtATime();
    }

    // The lookup of a repeat or of a status falls silent just before the check is due, and its window goes with it. The check
    // that waited behind it begins its own at once and not an attempt later: the store was silent all that time.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_lookup_that_ends_just_before_the_check_of_an_idle_master_does_not_put_off_its_end_and_a_store_back_by_then_keeps_it(
        bool ofARepeat, bool back)
    {
        await using var stalled = await OpenAsync(checks: true);
        await stalled.ResultAsync(stalled.Insert(1));
        var lookup = stalled.HoldNextLookup("the lookup", ignoresToken: false);
        stalled.SilenceStore();
        stalled.Move(Interval - Tick);
        Task asking = ofARepeat
            ? stalled.Pieces.InsertAsync(PieceSchema.Of(1, 4), stalled.Ids[0]).AsTask()
            : stalled.Master.GetOperationStatusAsync(stalled.Ids[0]).AsTask();
        await lookup.BegunAsync();
        stalled.Move(Tick);

        stalled.Move(Attempt - Tick);
        await Eventually.EndsAsync(asking);
        await stalled.AskedAsync(0, "once the lookup had ended");
        await stalled.WindowBeginsAsync();
        stalled.Move(Attempt);
        if (back)
        {
            await stalled.PausesAsync();
            stalled.ReturnStore();
            stalled.Move(Recovery - Attempt - Tick);
            await stalled.WaitsAsync();
            stalled.Move(Tick);
            await stalled.GoesOnAsync(2, position: 2);
        }
        else
        {
            await stalled.MoveInsideWindowAsync(Recovery - Attempt - Tick);
            stalled.Move(Tick);
            await stalled.FaultsAsync("40 seconds after it last had its store");
            stalled.ExpectOneCallAtATime();
        }

        await stalled.ReturnedAsync();
    }

    // What the check costs a write: the turn is held for the question and for nothing longer.
    [Fact]
    public async Task A_check_of_the_leadership_that_never_returns_is_given_up_and_the_write_that_waited_behind_it_commits()
    {
        await using var stalled = await OpenAsync(checks: true);
        var question = stalled.HoldNextQuestion("the check of the leadership");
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
