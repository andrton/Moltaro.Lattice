using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// The store says that it rolled a commit back after the engine has given it up. While that commit is the last one of its
// group and nobody was told an outcome, this is the outcome of the group: once the store confirms the leadership, its writes
// end with Unavailable, nothing is sent again, and the master goes on (ILatticePersistenceSession). At the end of the window
// it is in ReturnAtTheEndTests.
public sealed class LateRejectionTests
{
    [Fact]
    public async Task A_rejection_that_comes_while_the_master_asks_whether_it_leads_ends_the_write_without_a_lookup_or_another_send()
    {
        await using var stalled = await OpenAsync();
        var commit = stalled.HoldNextCommit(arrived: false);
        var question = stalled.HoldNextQuestion();
        var write = stalled.Insert(1);
        await stalled.GiveUpAsync(commit);
        await question.BegunAsync();

        await RefuseAsync(commit);
        Assert.False(write.IsCompleted, "The write had its outcome before the master had its store.");
        question.Return();
        await FailureAsync(write, LatticeErrorEnum.Unavailable, stalled.Ids[0]);
        Assert.Empty(stalled.Provider.Lookups);
        await ExpectRefusedOnceAsync(stalled);
    }

    // The lookup finds no receipt, or it meets what held the commit up and does not return either.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_rejection_that_comes_during_the_lookup_of_the_receipt_ends_the_write_and_nothing_is_sent_again(bool answered)
    {
        await using var stalled = await OpenAsync();
        var commit = stalled.HoldNextCommit(arrived: false);
        var lookup = stalled.HoldNextLookup("the lookup that settles the group", ignoresToken: false);
        var write = stalled.Insert(1);
        await stalled.GiveUpAsync(commit);
        await lookup.BegunAsync();

        await RefuseAsync(commit);
        if (answered)
        {
            lookup.Return();
        }
        else
        {
            var arms = stalled.Clock.ArmCount;
            stalled.Move(Attempt);
            await stalled.DriveAsync(arms, () => write.IsCompleted, "The write did not end once the master had its store.");
        }

        await FailureAsync(write, LatticeErrorEnum.Unavailable, stalled.Ids[0]);
        Assert.Equal([stalled.Ids[0]], stalled.Provider.Lookups);
        await ExpectRefusedOnceAsync(stalled);
    }

    // The rejection is not of the last commit, so it says nothing of the group: the receipt does.
    [Fact]
    public async Task After_a_rejection_of_the_first_commit_a_second_one_that_arrived_and_is_given_up_too_is_found_and_published()
    {
        await using var stalled = await OpenAsync();
        var (first, second, write) = await SendTwiceAsync(stalled, secondArrives: true);

        await RefuseAsync(first);
        await stalled.GiveUpAsync(second);
        await stalled.PausesAsync();
        stalled.Move(Step);
        Assert.Equal(1UL, (await stalled.ResultAsync(write)).Position.Sequence);
        Assert.Equal(2, stalled.Provider.Commits.Count);
        second.Return();
        await stalled.ReturnedAsync();
        await stalled.GoesOnAsync(2, position: 2);
    }

    [Fact]
    public async Task After_a_rejection_of_the_first_commit_the_outcome_of_a_second_one_that_is_given_up_too_is_unknown()
    {
        await using var stalled = await OpenAsync();
        var (first, second, write) = await SendTwiceAsync(stalled);

        await RefuseAsync(first);
        stalled.TakeStoreAway();
        await stalled.GiveUpAsync(second);
        await stalled.PausesAsync();
        stalled.Move(Recovery);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[0]);
        await stalled.FaultsAsync("at the end of its window");
        Assert.Equal(2, stalled.Provider.Commits.Count);
    }

    // The second send never had a thread, so the store can hold nothing but the first.
    [Fact]
    public async Task A_rejection_counts_although_the_group_was_to_be_sent_again_when_that_commit_was_never_made()
    {
        await using var stalled = await OpenAsync();
        var commit = stalled.HoldNextCommit(arrived: false);
        var lookup = stalled.HoldNextLookup("the lookup that settles the group");
        var write = stalled.Insert(1);
        await stalled.GiveUpAsync(commit);
        await lookup.BegunAsync();
        var held = stalled.HoldNextCallBeforeItBegins();

        // On a thread of its own, as a provider returns: the master may go on there, and then it is held there.
        var returning = OwnThread.Run(lookup.Return);
        await held.ReachedAsync(write);

        var question = stalled.HoldNextQuestion();
        stalled.Move(Attempt);
        await stalled.PausesAsync();
        stalled.Move(Step);
        await question.BegunAsync();
        await RefuseAsync(commit);
        question.Return();
        await FailureAsync(write, LatticeErrorEnum.Unavailable, stalled.Ids[0]);
        Assert.False(held.HasContinued, "The second send had its thread before the write ended.");

        held.Release();
        await Eventually.HoldsAsync(() => held.HasContinued, "The second send did not have its thread.");
        Assert.Null(await Eventually.EndsAsync(returning));
        await ExpectRefusedOnceAsync(stalled);
    }

    // The store answers and does not confirm, as while its standby is away. The rejection ends neither the window nor a pause.
    // Nothing of the write is in doubt, so no group is kept for the time when the store confirms again.
    [Fact]
    public async Task A_rejected_write_whose_window_ends_while_the_store_does_not_confirm_ends_with_Unavailable_and_leaves_no_group_to_settle()
    {
        await using var stalled = await OpenAsync();
        var commit = stalled.HoldNextCommit(arrived: false);
        stalled.TakeStoreAway(answers: true);
        var write = stalled.Insert(1);
        await stalled.GiveUpAsync(commit);
        await stalled.AskedAsync(0, "once the commit was given up");

        await RefuseAsync(commit);
        await stalled.MoveInsideWindowAsync(Recovery - Tick);
        Assert.False(write.IsCompleted, "The write had its outcome before the window ended.");
        stalled.Move(Tick);
        await FailureAsync(write, LatticeErrorEnum.Unavailable, stalled.Ids[0]);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, stalled.Master.State);

        stalled.ReturnStore();
        await ExpectRefusedOnceAsync(stalled);
        Assert.Empty(stalled.Provider.Lookups);
    }

    // The first commit is given up and not found, and the second one is out.
    private static async Task<(StuckCall First, StuckCall Second, Task<LatticeWriteResult> Write)> SendTwiceAsync(StalledMaster stalled,
        bool secondArrives = false)
    {
        var first = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(1);
        await first.BegunAsync();
        var second = stalled.HoldNextCommit(arrived: secondArrives);
        stalled.Move(Attempt);
        await second.BegunAsync();
        return (first, second, write);
    }

    // The write was sent once and is not in the store, which the master still leads: the next write takes its place.
    private static async Task ExpectRefusedOnceAsync(StalledMaster stalled)
    {
        Assert.Single(stalled.Provider.Commits);
        await stalled.GoesOnAsync(2, position: 1);
        await stalled.ReturnedAsync();
    }
}
