using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// When a master whose commit does not return knows that it has lost its store: one attempt and one recovery wait after the
// last progress, and an attempt more when the group was sent again just before that. Then every write has its outcome and
// the master answers nothing.
public sealed class UnreachableStoreTests
{
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_a_store_that_is_not_reached_a_master_is_Ready_until_35_seconds_after_the_last_progress_and_Faulted_then(bool arrived)
    {
        await using var stalled = await OpenAsync();
        Assert.Equal(TimeSpan.FromSeconds(35), Attempt + Recovery);
        var call = stalled.HoldNextCommit(arrived);
        stalled.TakeStoreAway();
        var write = stalled.Insert(1);
        await call.BegunAsync();
        var behind = stalled.Insert(2);
        await stalled.GiveUpAsync(call);
        await stalled.AskedAsync(0, "once the commit was given up");

        await stalled.MoveInsideWindowAsync(Recovery - Tick);
        Assert.False(write.IsCompleted);
        Assert.False(behind.IsCompleted);
        Assert.Null(stalled.Pieces.Get(1L));

        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[0]);
        await FailureAsync(behind, LatticeErrorEnum.Unavailable, stalled.Ids[1]);
        await stalled.FaultsAsync("35 seconds after the last progress");
        await stalled.ReturnedAsync(but: 1);
        Assert.Single(stalled.Provider.Commits);
        stalled.ExpectOneCallAtATime();
    }

    // As above, and each question lasts until its token fires, so the end of the window ends the last one.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task With_a_store_that_answers_no_question_a_master_is_Faulted_35_seconds_after_the_last_progress_too()
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived: true);
        stalled.SilenceStore();
        var write = stalled.Insert(1);
        await stalled.GiveUpAsync(call);
        await stalled.AskedAsync(0, "once the commit was given up");

        // Each question lasts an attempt, and a pause of a few steps follows it. As many as have room for that: how many steps
        // the pause takes here depends on when the engine arms its timers.
        var moved = TimeSpan.Zero;
        var questions = 0;
        while (moved + (2 * Attempt) < Recovery)
        {
            var asked = stalled.Asked;
            var arms = stalled.Clock.ArmCount;
            stalled.Move(Attempt);
            moved += Attempt + await stalled.DriveAsync(arms, () => stalled.Asked > asked, "The master did not ask its store again.");
            questions++;
        }

        Assert.True(questions >= 2 && moved < Recovery, $"The master asked {questions} times more in {moved}.");
        stalled.Move(Recovery - Tick - moved);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);
        Assert.False(write.IsCompleted);

        stalled.Move(Tick);
        await stalled.FaultsAsync("35 seconds after the last progress");
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[0]);
    }

    // A provider that breaks its duty as well: the last question of the window begins just before the end and returns for no
    // token. The engine may wait for it one more attempt, and no longer.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task With_a_provider_that_ignores_its_tokens_a_master_is_Faulted_a_recovery_wait_and_two_attempts_after_the_last_progress_at_the_latest()
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived: true);
        stalled.TakeStoreAway();
        var write = stalled.Insert(1);
        await stalled.GiveUpAsync(call);
        await stalled.AskedAsync(0, "once the commit was given up");
        await stalled.PausesAsync();

        var question = stalled.HoldNextQuestion("the last question of the window");
        stalled.Move(Recovery - Step);
        await question.BegunAsync();
        stalled.Move(Step);
        await Eventually.HoldsAsync(() => stalled.Master.State == LatticeDatabaseStateEnum.Faulted || stalled.Clock.HasTimerDueIn(Attempt),
            "The engine set no end to its wait for a question whose token has fired.");
        stalled.Move(Attempt);
        await stalled.FaultsAsync("a recovery wait and two attempts after the last progress");
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[0]);
        await stalled.ReturnedAsync(but: 2);
        stalled.ExpectOneCallAtATime();
    }

    // The window bounds the start of the second send and not the send itself.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_group_sent_again_just_before_its_window_ends_has_a_whole_attempt_and_the_master_is_Faulted_40_seconds_after_the_first_silence()
    {
        await using var stalled = await OpenAsync();
        var first = stalled.HoldNextCommit(arrived: false);
        stalled.TakeStoreAway();
        var write = stalled.Insert(1);
        await stalled.GiveUpAsync(first);
        await stalled.AskedAsync(0, "once the commit was given up");
        await stalled.PausesAsync();

        // The store is there for one question at the very end of the window.
        var second = stalled.HoldNextCommit(arrived: false);
        stalled.ReturnStore();
        stalled.Move(Recovery - Tick);
        var token = await second.BegunAsync();
        stalled.TakeStoreAway();
        stalled.Move(Tick);
        stalled.Move(Attempt - (2 * Tick));
        Assert.False(token.IsCancellationRequested, "The end of the window ended a send that had begun.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);
        Assert.False(write.IsCompleted);

        // 40 seconds less a tick.
        stalled.Move(Tick);
        await stalled.FaultsAsync("once the second send was given up");
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[0]);
        Assert.Equal(2, stalled.Provider.Commits.Count);
        await stalled.ReturnedAsync(but: 2);
    }

    // A server that answers and does not confirm, as while its standby is away: nobody else can lead there.
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_a_store_that_answers_and_does_not_confirm_a_master_tells_its_writes_at_35_seconds_and_stays_Ready(bool arrived)
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived);
        stalled.TakeStoreAway(answers: true);
        var write = stalled.Insert(1);
        await call.BegunAsync();
        var behind = stalled.Insert(2);
        await stalled.GiveUpAsync(call);
        await stalled.AskedAsync(0, "once the commit was given up");
        await stalled.MoveInsideWindowAsync(Recovery - Tick);
        Assert.False(write.IsCompleted);
        Assert.False(behind.IsCompleted);

        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[0]);
        await FailureAsync(behind, LatticeErrorEnum.Unavailable, stalled.Ids[1]);
        var status = stalled.Master.GetLocalStatus();
        Assert.Equal((LatticeDatabaseStateEnum.Ready, LatticeStatusReasonEnum.StoreNotConfirming), (status.State, status.Reason));
        Assert.Null(stalled.Pieces.Get(1L));

        // The store confirms again, with the first call still out: the told group is settled by its receipt and never sent again.
        var arms = stalled.Clock.ArmCount;
        stalled.ReturnStore();
        var next = stalled.Insert(3);
        stalled.Move(Step);
        await stalled.DriveAsync(arms, () => next.IsCompleted, "The write after the absence did not end.");
        Assert.Equal(arrived ? 2UL : 1UL, (await next).Position.Sequence);
        Assert.Equal(arrived, stalled.Pieces.Get(1L) is not null);
        Assert.Single(stalled.Provider.Commits, ids => ids.Contains(stalled.Ids[0]));
        Assert.Equal(1, stalled.Provider.CallsOut);
        Assert.Equal(LatticeStatusReasonEnum.None, stalled.Master.GetLocalStatus().Reason);
        stalled.ExpectOneCallAtATime();
    }
}
