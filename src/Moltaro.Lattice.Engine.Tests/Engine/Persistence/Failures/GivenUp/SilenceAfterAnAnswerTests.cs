using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// The store says something once more and is silent from then on. A window decides what its callers are told; the master ends
// with the silence, which begins with the end of the first attempt without a word of the store and goes on over the ends of
// windows: one recovery wait later (docs/design/milestone-1-engine-contract.md, "A store that answers and does not confirm").
public sealed class SilenceAfterAnAnswerTests
{
    // Between the last word of the store and the end of the first attempt without another: the pause before the next question,
    // for which these tests move the clock by a whole step, and that attempt.
    private static readonly TimeSpan FirstSilentAttempt = Step + Attempt;

    // The bound of the wait for the turn, which tells who waits for it.
    private static readonly TimeSpan TurnWait = Recovery + (2 * Attempt);

    // Another session holds the store: an instance that is about to take it. Then the store is silent, or it is free for one
    // question before, and the group that was sent again has no answer. Meanwhile the other instance changes an entity.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replaced_master_that_told_its_writes_is_Faulted_one_recovery_wait_after_the_first_attempt_without_a_word_of_its_store(bool ledAgain)
    {
        await using var stalled = await OpenAsync();
        await stalled.ResultAsync(stalled.Insert(1));
        var commit = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(2);
        await commit.BegunAsync();
        var behind = stalled.Insert(3);
        stalled.SilenceStore();
        if (ledAgain)
        {
            _ = stalled.AnswerNextQuestion(leads: true);
        }

        var answered = stalled.AnswerNextQuestion(leads: false);
        stalled.Move(Attempt);
        await answered.WaitAsync(Bound);
        await stalled.PausesAsync();
        await using var second = await DurableMaster.OpenAsync(stalled.Provider.Copy());
        await second.Set<PieceSchema.Piece>().ReplaceAsync(PieceSchema.Of(1, 9)).AsTask().WaitAsync(Bound);

        var again = ledAgain ? stalled.HoldNextCommit(arrived: false) : null;
        stalled.Move(Step);
        await (again is null ? stalled.AskedAsync(0, "after its pause") : again.BegunAsync());
        stalled.Move(Attempt);

        // The callers are told at the end of their window, and the master goes on: its store has been silent for less.
        await stalled.MoveInsideWindowAsync(Recovery - FirstSilentAttempt - Tick);
        Assert.False(write.IsCompleted);
        Assert.False(behind.IsCompleted);
        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[1]);
        await FailureAsync(behind, LatticeErrorEnum.Unavailable, stalled.Ids[2]);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);

        var late = stalled.Insert(4);
        await stalled.MoveInsideWindowAsync(FirstSilentAttempt - Tick);
        Assert.Equal(4, stalled.Pieces.Get(1L)!.Name.Length);
        Assert.False(late.IsCompleted);
        stalled.Move(Tick);
        await stalled.FaultsAsync("one recovery wait after the first attempt without a word of its store");
        await FailureAsync(late, LatticeErrorEnum.Unavailable, stalled.Ids[3]);
        Assert.Equal(9, second.Set<PieceSchema.Piece>().Get(1L)!.Name.Length);
        stalled.ExpectOneCallAtATime();
    }

    // Nothing of the write was sent, so that it is refused and no group stays in doubt. The check of the leadership, which
    // waited behind the window, asks on.
    [Fact]
    public async Task The_silence_goes_on_for_the_check_of_the_leadership_behind_a_window_in_which_a_write_was_refused()
    {
        await using var stalled = await OpenAsync(checks: true);
        await stalled.ResultAsync(stalled.Insert(1));
        var commit = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(2);
        await commit.BegunAsync();
        stalled.SilenceStore();
        var answered = stalled.AnswerNextQuestion(leads: false);
        commit.Fail(new LatticeException(LatticeErrorEnum.LeadershipLost, "The connection had ended before anything was sent."));
        await answered.WaitAsync(Bound);
        await stalled.PausesAsync();
        stalled.Move(Step);
        await stalled.AskedAsync(0, "after its pause");
        stalled.Move(Attempt);
        await UntilATurnIsWaitedForAsync(stalled);

        await stalled.MoveInsideWindowAsync(Recovery - FirstSilentAttempt - Tick);
        Assert.False(write.IsCompleted);
        var asked = stalled.Asked;
        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.Unavailable, stalled.Ids[1]);
        await stalled.AskedAsync(asked, "for the check behind the window");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);

        stalled.Move(Attempt);
        await stalled.MoveInsideWindowAsync(FirstSilentAttempt - Attempt - Tick);
        stalled.Move(Tick);
        await stalled.FaultsAsync("one recovery wait after the first attempt without a word of its store");
        stalled.ExpectOneCallAtATime();
    }

    // The store has answered every question of a window, and the end of the window cuts the next one before it was made: nobody
    // has asked the store, so it was not silent. The silence begins with the question of the check behind the window.
    [Fact]
    public async Task A_question_that_the_end_of_its_window_cut_before_it_was_made_begins_no_silence()
    {
        await using var stalled = await OpenAsync(checks: true);
        await stalled.ResultAsync(stalled.Insert(1));
        var commit = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(2);
        await commit.BegunAsync();
        stalled.TakeStoreAway(answers: true);
        commit.Fail(new LatticeException(LatticeErrorEnum.LeadershipLost, "The connection had ended before anything was sent."));
        await stalled.PausesAsync();
        stalled.Move(Interval);
        await UntilATurnIsWaitedForAsync(stalled);
        await stalled.PausesAsync();

        var question = stalled.HoldNextCallBeforeItBegins();
        stalled.SilenceStore();
        stalled.Move(Recovery - Interval - Tick);
        await question.ReachedAsync(write);
        var asked = stalled.Asked;
        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.Unavailable, stalled.Ids[1]);

        await stalled.AskedAsync(asked, "for the check behind the window");
        stalled.Move(Attempt);
        await LastsAsync(stalled, Recovery);
        await stalled.FaultsAsync("an attempt and a recovery wait after the window");
        stalled.ExpectOneCallAtATime();
    }

    // As in a process that has no free thread. The master does not know whether its store is there, so the time counts: it would
    // otherwise answer from old data for longer than it promises.
    [Fact]
    public async Task A_question_that_had_no_thread_within_its_attempt_begins_the_silence()
    {
        await using var stalled = await OpenAsync();
        await stalled.ResultAsync(stalled.Insert(1));
        var commit = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(2);
        await commit.BegunAsync();
        stalled.SilenceStore();
        var answered = stalled.AnswerNextQuestion(leads: false);
        stalled.Move(Attempt);
        await answered.WaitAsync(Bound);
        await stalled.PausesAsync();

        var question = stalled.HoldNextCallBeforeItBegins();
        stalled.Move(Step);
        await question.ReachedAsync(write);
        stalled.Move(Attempt);
        await stalled.MoveInsideWindowAsync(Recovery - FirstSilentAttempt - Tick);
        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[1]);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);

        await stalled.MoveInsideWindowAsync(FirstSilentAttempt - Tick);
        stalled.Move(Tick);
        await stalled.FaultsAsync("one recovery wait after the end of the attempt that had no thread");
        stalled.ExpectOneCallAtATime();
    }

    // Nobody writes, and the check of the leadership ends with its answer.
    [Fact]
    public async Task An_idle_master_whose_check_got_the_last_word_of_its_store_is_Faulted_40_seconds_after_it()
    {
        await using var stalled = await OpenAsync(checks: true);
        Assert.Equal(TimeSpan.FromSeconds(40), Interval + Attempt + Recovery);
        stalled.SilenceStore();
        var answered = stalled.AnswerNextQuestion(leads: false);
        stalled.Move(Interval);
        await answered.WaitAsync(Bound);
        await stalled.WaitsAsync();

        stalled.Move(Interval - Tick);
        Assert.Equal(0, stalled.Asked);
        stalled.Move(Tick);
        await stalled.AskedAsync(0, "at its next check");
        stalled.Move(Attempt);
        await LastsAsync(stalled, Recovery);
        await stalled.FaultsAsync("40 seconds after the last word of its store");
    }

    // While its standby is away the store answers a question at once and then keeps the commit that belongs to it. So the master
    // hears that the store does not confirm only when the attempt ends, one attempt after the store last said anything.
    [Fact]
    public async Task An_idle_master_whose_store_fell_silent_while_it_waited_for_its_standby_is_Faulted_45_seconds_after_it()
    {
        await using var stalled = await OpenAsync(checks: true);
        Assert.Equal(TimeSpan.FromSeconds(45), Attempt + Interval + Attempt + Recovery);
        stalled.SilenceStore();
        var question = stalled.HoldNextQuestion();
        stalled.Move(Interval);
        await question.BegunAsync();
        stalled.Move(Attempt);
        Doubt(question);
        await stalled.WaitsAsync();

        stalled.Move(Interval - Tick);
        Assert.Equal(0, stalled.Asked);
        stalled.Move(Tick);
        await stalled.AskedAsync(0, "at its next check");
        stalled.Move(Attempt);
        await LastsAsync(stalled, Recovery);
        await stalled.FaultsAsync("45 seconds after its store last said anything");
    }

    // As above, for a master that told its writes: their window ends in between.
    [Fact]
    public async Task A_master_that_told_its_writes_and_whose_store_fell_silent_while_it_waited_for_its_standby_is_Faulted_41_seconds_after_it()
    {
        await using var stalled = await OpenAsync();
        Assert.Equal(TimeSpan.FromSeconds(41), Attempt + FirstSilentAttempt + Recovery);
        await stalled.ResultAsync(stalled.Insert(1));
        var commit = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(2);
        await commit.BegunAsync();
        stalled.SilenceStore();
        var question = stalled.HoldNextQuestion();
        stalled.Move(Attempt);
        await question.BegunAsync();
        stalled.Move(Attempt);
        Doubt(question);
        await stalled.PausesAsync();
        stalled.Move(Step);
        await stalled.AskedAsync(0, "after its pause");
        stalled.Move(Attempt);

        await stalled.MoveInsideWindowAsync(Recovery - Attempt - FirstSilentAttempt - Tick);
        Assert.False(write.IsCompleted);
        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[1]);

        await stalled.MoveInsideWindowAsync(Attempt + FirstSilentAttempt - Tick);
        stalled.Move(Tick);
        await stalled.FaultsAsync("41 seconds after its store last said anything");
        stalled.ExpectOneCallAtATime();
    }

    // The last answer comes a moment before the end of a window, and the silence begins inside the next one. That window has no
    // answer, and it ends the master before the silence would.
    [Fact]
    public async Task A_master_whose_store_answered_last_just_before_the_end_of_a_window_is_Faulted_at_the_end_of_the_next_one()
    {
        await using var stalled = await OpenAsync();
        var write = await FallSilentAfterOneAnswerAsync(stalled);
        var question = stalled.HoldNextQuestion();
        stalled.Move(Recovery - FirstSilentAttempt - Tick);
        await question.BegunAsync();
        Doubt(question);
        await stalled.PausesAsync();
        Assert.False(write.IsCompleted);
        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[1]);

        await stalled.PausesAsync();
        var asked = stalled.Asked;
        stalled.Move(Step);
        await stalled.AskedAsync(asked, "after its pause");
        stalled.Move(Attempt);
        await stalled.MoveInsideWindowAsync(Recovery - FirstSilentAttempt - Step);
        stalled.Move(Step - Tick);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);
        stalled.Move(Tick);
        await stalled.FaultsAsync("at the end of the window without an answer");
        stalled.ExpectOneCallAtATime();
    }

    // The end of the silence fires the token of the question, and the engine waits one more attempt for a provider that does not
    // return then. Without that the master would end at once.
    [Fact]
    public async Task A_silence_that_ends_during_a_question_whose_provider_ignores_its_token_ends_the_master_one_attempt_later()
    {
        await using var stalled = await OpenAsync();
        var write = await FallSilentAfterOneAnswerAsync(stalled);
        await stalled.MoveInsideWindowAsync(Recovery - FirstSilentAttempt - Tick);
        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[1]);

        await stalled.PausesAsync();
        var question = stalled.HoldNextQuestion();
        stalled.Move(FirstSilentAttempt - Tick);
        var token = await question.BegunAsync();
        Assert.False(token.IsCancellationRequested);
        stalled.Move(Tick);
        await Eventually.HoldsAsync(() => token.IsCancellationRequested, "The end of the silence did not end the attempt of the question.");
        Assert.True(stalled.Clock.HasTimerDueIn(Attempt), "The engine does not wait one more attempt for the question.");

        stalled.Move(Attempt - Tick);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);
        stalled.Move(Tick);
        await stalled.FaultsAsync("one attempt after the end of the silence");
        await stalled.ReturnedAsync(but: 2);
        stalled.ExpectOneCallAtATime();
    }

    // Each answer comes a moment before the silence would end the master, behind the end of one window and inside the next.
    [Fact]
    public async Task A_store_that_answers_once_just_before_each_recovery_wait_of_silence_has_passed_keeps_its_master_Ready()
    {
        await using var stalled = await OpenAsync();
        await stalled.ResultAsync(stalled.Insert(1));
        var commit = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(2);
        await commit.BegunAsync();
        stalled.SilenceStore();
        var answered = stalled.AnswerNextQuestion(leads: false);
        stalled.Move(Attempt);
        await answered.WaitAsync(Bound);
        await stalled.PausesAsync();

        // Both count from the first answer, with which the first window begins.
        var now = TimeSpan.Zero;
        var windowEnds = Recovery;
        for (var answers = 1; answers <= 4; answers++)
        {
            var asked = stalled.Asked;
            stalled.Move(Step);
            await stalled.AskedAsync(asked, "after its pause");
            stalled.Move(Attempt);
            now += FirstSilentAttempt;
            var silenceEnds = now + Recovery;

            await stalled.MoveInsideWindowAsync(windowEnds - Tick - now);
            stalled.Move(Tick);
            now = windowEnds;
            windowEnds += Recovery;
            await stalled.PausesAsync();

            answered = stalled.AnswerNextQuestion(leads: false);
            stalled.Move(silenceEnds - Tick - now);
            now = silenceEnds - Tick;
            await answered.WaitAsync(Bound);
            await stalled.PausesAsync();
            Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);
        }

        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[1]);
        stalled.ReturnStore();
        stalled.Move(Step);
        await stalled.GoesOnAsync(3, position: 2);
    }

    // Between a lookup without an answer and the next check lies more than a recovery wait in which nobody asks the store. That
    // time is no silence: the store may have been there all the while.
    [Fact]
    public async Task A_time_in_which_the_store_was_not_asked_does_not_count_and_the_master_asks_for_an_attempt_and_a_recovery_wait_before_it_ends()
    {
        var interval = Recovery + (3 * Attempt);
        await using var stalled = await OpenAsync(checks: true, interval: interval);
        await stalled.ResultAsync(stalled.Insert(1));
        var lookup = stalled.HoldNextLookup("the lookup of the status", ignoresToken: false);
        stalled.SilenceStore();
        var asking = stalled.Master.GetOperationStatusAsync(stalled.Ids[0]).AsTask();
        await lookup.BegunAsync();
        stalled.Move(Attempt);
        await Eventually.EndsAsync(asking);
        await stalled.WaitsAsync();

        stalled.Move(interval - Attempt);
        await stalled.AskedAsync(0, "at its check");
        stalled.Move(Attempt - Tick);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);
        Assert.Equal(1, stalled.Asked);
        stalled.Move(Tick);
        await LastsAsync(stalled, Recovery);
        await stalled.FaultsAsync("an attempt and a recovery wait after its check");
    }

    // A lookup that was never made, and behind it a commit that the store rolls back. That is a word of the store, so the silence
    // begins anew with the check behind both.
    [Fact]
    public async Task A_definite_rejection_is_a_word_of_the_store()
    {
        await using var stalled = await OpenAsync(checks: true);
        await stalled.ResultAsync(stalled.Insert(1));
        stalled.Move(Step);
        var (commit, write) = await SendBehindALookupNeverMadeAsync(stalled);
        await UntilATurnIsWaitedForAsync(stalled);

        await RefuseAsync(commit);
        await FailureAsync(write, LatticeErrorEnum.Unavailable, stalled.Ids[1]);
        await stalled.AskedAsync(0, "for the check behind the write");
        stalled.Move(Attempt);
        await LastsAsync(stalled, Recovery);
        await stalled.FaultsAsync("an attempt and a recovery wait after the rejection");
    }

    // A lookup that was never made, and behind it a commit that makes progress for longer than a recovery wait and then loses its
    // connection. The progress ended the silence of the lookup, so the store is asked again, and it is there.
    [Fact]
    public async Task A_master_whose_commit_made_progress_for_long_and_then_lost_its_connection_asks_its_store_again_and_goes_on()
    {
        await using var stalled = await OpenAsync();
        await stalled.ResultAsync(stalled.Insert(1));
        var (commit, write) = await SendBehindALookupNeverMadeAsync(stalled);
        MakeProgressBeyondARecoveryWait(stalled);
        var confirmations = stalled.Provider.Confirmations;

        stalled.ReturnStore();
        commit.Fail(new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The connection ended during the commit."));
        Assert.Equal(2UL, (await stalled.ResultAsync(write)).Position.Sequence);
        Assert.Equal(confirmations + 1, stalled.Provider.Confirmations);
        await stalled.GoesOnAsync(3, position: 3);
    }

    // As above, and the store falls silent during the commit: the silence begins with the end of the attempt of the commit.
    [Fact]
    public async Task A_master_whose_store_falls_silent_during_a_commit_that_made_progress_is_Faulted_35_seconds_after_the_last_progress()
    {
        await using var stalled = await OpenAsync();
        Assert.Equal(TimeSpan.FromSeconds(35), Attempt + Recovery);
        await stalled.ResultAsync(stalled.Insert(1));
        var (_, write) = await SendBehindALookupNeverMadeAsync(stalled);
        MakeProgressBeyondARecoveryWait(stalled);

        // The timer of the attempt falls due and arms itself for what the last report has left it.
        stalled.Move(Step);
        stalled.Move(Attempt - Step - Tick);
        Assert.Equal(0, stalled.Asked);
        stalled.Move(Tick);
        await stalled.AskedAsync(0, "once the commit was given up");
        stalled.Move(Attempt);
        await LastsAsync(stalled, Recovery - Attempt);
        await stalled.FaultsAsync("35 seconds after the last progress");
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[1]);
        stalled.ExpectOneCallAtATime();
    }

    // The commit of a write was given up, and with that its window began. The store answered the first question that it does not
    // confirm, and the attempt of the second one has just ended without a word: the silence begins.
    private static async Task<Task<LatticeWriteResult>> FallSilentAfterOneAnswerAsync(StalledMaster stalled)
    {
        await stalled.ResultAsync(stalled.Insert(1));
        var commit = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(2);
        await commit.BegunAsync();
        stalled.SilenceStore();
        var answered = stalled.AnswerNextQuestion(leads: false);
        stalled.Move(Attempt);
        await answered.WaitAsync(Bound);
        await stalled.PausesAsync();
        stalled.Move(Step);
        await stalled.AskedAsync(0, "after its pause");
        stalled.Move(Attempt);
        await stalled.PausesAsync();
        return write;
    }

    // The attempt of a lookup has just ended before the lookup had a thread, and the commit of the write that waited behind it
    // is out. A lookup that was made would have taken its connection with it, and no commit goes out without one
    // (ILatticePersistenceSession). Every question of the master is silent.
    private static async Task<(StuckCall Commit, Task<LatticeWriteResult> Write)> SendBehindALookupNeverMadeAsync(StalledMaster stalled)
    {
        var lookup = stalled.HoldNextCallBeforeItBegins();
        stalled.SilenceStore();
        var asking = stalled.Master.GetOperationStatusAsync(stalled.Ids[0]).AsTask();
        await lookup.ReachedAsync(asking);
        var commit = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(2);
        await UntilATurnIsWaitedForAsync(stalled);
        stalled.Move(Attempt);
        await Eventually.EndsAsync(asking);
        await commit.BegunAsync();
        return (commit, write);
    }

    // The commit is out. The store takes more of it a step before each attempt would end, the last time beyond a recovery wait.
    private static void MakeProgressBeyondARecoveryWait(StalledMaster stalled)
    {
        for (var passed = TimeSpan.Zero; passed <= Recovery; passed += Attempt - Step)
        {
            stalled.Move(Attempt - Step);
            stalled.Provider.CommitProgress!();
        }
    }

    // The attempt of a question has just ended, and the time given is left of the silence. The attempt of the last question but
    // one ends a step before the end, and only a master that is still there pauses after it: one that had ended would not.
    private static async Task LastsAsync(StalledMaster stalled, TimeSpan left)
    {
        await stalled.MoveInsideWindowAsync(left - Attempt - Step);
        stalled.Move(Attempt);
        await stalled.MoveInsideWindowAsync(Step - Tick);
        stalled.Move(Tick);
    }

    // Since the clock moved last.
    private static Task UntilATurnIsWaitedForAsync(StalledMaster stalled) =>
        Eventually.HoldsAsync(() => stalled.Clock.HasTimerDueIn(TurnWait), "Nobody came to wait for the turn of the store.");
}
