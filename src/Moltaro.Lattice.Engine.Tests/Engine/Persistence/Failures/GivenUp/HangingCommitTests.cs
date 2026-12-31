using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A commit that makes no progress for PersistenceAttemptTimeout is given up: the engine waits for it no longer, its outcome
// is unknown, and the window of PersistenceRecoveryTimeout begins, in which the engine asks for the leadership beside it
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
public sealed class HangingCommitTests
{
    // Arrived: the receipt settles the group. Otherwise it is sent again, over the call that is still out.
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_commit_that_never_returns_is_given_up_after_one_attempt_and_its_write_and_the_one_behind_it_are_published_once(bool arrived)
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived);
        var write = stalled.Insert(1);
        var token = await call.BegunAsync();
        var behind = stalled.Insert(2);
        stalled.Move(Attempt - Tick);
        Assert.False(token.IsCancellationRequested, "The commit was given up before PersistenceAttemptTimeout.");
        Assert.Equal(0, stalled.Provider.Confirmations);

        // The store confirms at once, so nothing more has to pass.
        stalled.Move(Tick);
        var result = await stalled.ResultAsync(write);
        Assert.Equal((stalled.Ids[0], 1UL), (result.OperationId, result.Position.Sequence));
        Assert.Equal(2UL, (await stalled.ResultAsync(behind)).Position.Sequence);
        Assert.Equal(1, stalled.Provider.CallsOut);
        Assert.Equal(1, stalled.Provider.Confirmations);
        Assert.Equal(arrived ? 1 : 2, stalled.Provider.Commits.Count(ids => ids.Contains(stalled.Ids[0])));
        Assert.Equal(stalled.Ids, stalled.Provider.Journal.Select(entry => entry.OperationId));
        Assert.NotNull(stalled.Pieces.Get(1L));
        Assert.NotNull(stalled.Pieces.Get(2L));
        await stalled.GoesOnAsync(3, position: 3);
    }

    // A commit that still makes progress is none that is given up, however long it takes.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_commit_is_given_up_one_attempt_after_its_last_progress_and_not_before()
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(1);
        var token = await call.BegunAsync();
        for (var part = 0; part < 10; part++)
        {
            stalled.Move(Attempt - Step);
            stalled.Provider.CommitProgress!();
        }

        stalled.Move(Attempt - Tick);
        Assert.False(token.IsCancellationRequested, "The commit was given up although it had made progress.");
        Assert.Equal(0, stalled.Provider.Confirmations);

        // A timer that finds less than a millisecond left waits for a millisecond.
        stalled.Move(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1UL, (await stalled.ResultAsync(write)).Position.Sequence);
        Assert.Equal(1, stalled.Provider.CallsOut);
        await stalled.GoesOnAsync(2, position: 2);
    }

    // Each commit given up follows a confirmation of the store, so several can be out at once.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_group_whose_commits_do_not_return_one_after_another_is_sent_again_until_one_does_and_is_published_once()
    {
        await using var stalled = await OpenAsync();
        var first = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(1);
        await first.BegunAsync();
        var second = stalled.HoldNextCommit(arrived: false);
        stalled.Move(Attempt);
        await second.BegunAsync();
        var third = stalled.HoldNextCommit(arrived: true);
        stalled.Move(Attempt);
        await third.BegunAsync();
        Assert.Equal(3, stalled.Provider.CallsOut);

        stalled.Move(Attempt);
        Assert.Equal(1UL, (await stalled.ResultAsync(write)).Position.Sequence);
        Assert.Equal(3, stalled.Provider.Commits.Count);
        first.Return();
        second.Return();
        third.Return();
        await stalled.ReturnedAsync();
        await stalled.GoesOnAsync(2, position: 2);
    }

    // The provider says at the token that nothing was committed. A call given up has no result, so the group is settled as
    // any other whose outcome is unknown.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_commit_that_ends_by_its_token_is_an_unknown_outcome_whatever_the_provider_says_then()
    {
        await using var stalled = await OpenAsync();
        stalled.Provider.Committing = cancellationToken =>
        {
            stalled.Provider.Committing = null;
            return Task.Delay(Timeout.Infinite, cancellationToken);
        };
        var write = stalled.Insert(1);
        await Eventually.HoldsAsync(() => stalled.Provider.CallsOut == 1, "The commit was not sent.");

        stalled.Move(Attempt);
        Assert.Equal(1UL, (await stalled.ResultAsync(write)).Position.Sequence);
        Assert.Equal(1, stalled.Provider.Confirmations);
        Assert.Equal([stalled.Ids[0]], stalled.Provider.Lookups);
        Assert.Equal(2, stalled.Provider.Commits.Count);
        await stalled.GoesOnAsync(2, position: 2);
    }

    // Reads go on while an outcome is unknown, from what is published.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task While_a_commit_is_given_up_and_the_store_is_away_reads_answer_what_was_published_before_it()
    {
        await using var stalled = await OpenAsync();
        await stalled.Insert(1).WaitAsync(Bound);
        var call = stalled.HoldNextCommit(arrived: true);
        stalled.TakeStoreAway();
        var write = stalled.Pieces.ReplaceAsync(PieceSchema.Of(1, 9)).AsTask();
        await stalled.GiveUpAsync(call);
        await stalled.AskedAsync(0, "once the commit was given up");
        await stalled.MoveInsideWindowAsync(Recovery - Tick);
        Assert.Equal(4, stalled.Pieces.Get(1L)!.Name.Length);
        Assert.Equal(1UL, stalled.Master.Position.Sequence);
        Assert.False(write.IsCompleted);

        stalled.Move(Tick);
        await stalled.FaultsAsync("at the end of its window");
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[1]);
    }
}
