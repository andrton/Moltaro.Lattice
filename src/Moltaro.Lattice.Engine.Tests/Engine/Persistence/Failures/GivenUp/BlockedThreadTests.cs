using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A provider that blocks a thread of the engine, as Npgsql does to whoever ends a connection while its cancel request is
// out. The thread is left behind with the call: every time, outcome and duty of a call given up is as without the block. The
// steps that a wrong engine would block run on threads of their own, so that the test fails and does not hang.
public sealed class BlockedThreadTests
{
    private const int Data = 64 * 1024;

    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(BlockedThreadEnum.Caller)]
    [InlineData(BlockedThreadEnum.Canceller)]
    public async Task A_commit_that_blocks_a_thread_is_given_up_after_one_attempt_and_its_write_is_published_within_the_window(BlockedThreadEnum blocks)
    {
        await using var stalled = await OpenAsync();
        await stalled.Insert(1).WaitAsync(Bound);
        var commit = stalled.HoldNextCommit(arrived: false, blocks);
        stalled.TakeStoreAway();
        var write = OwnThread.Run(() => stalled.Insert(2, data: Data));
        await commit.BegunAsync();
        var loan = new CommitLoan(stalled.Provider);

        // The end of the attempt. The callback of one timer may block, and the others that are due then run all the same, as
        // those of the system do.
        var passing = OwnThread.Run(() => stalled.Move(Attempt));
        await commit.BlockedAsync();
        stalled.Clock.DeliverDueTimers();
        await stalled.AskedAsync(0, "once the commit was given up, beside the blocked thread");
        Assert.NotNull(stalled.Pieces.Get(1L));
        Assert.Null(stalled.Pieces.Get(2L));
        Assert.False(write.IsCompleted);

        await stalled.PausesAsync();
        stalled.ReturnStore();
        stalled.Move(Recovery - Tick);
        Assert.Equal(2UL, (await stalled.ResultAsync(write)).Position.Sequence);
        await stalled.GoesOnAsync(3, position: 3);
        Assert.Equal(1, stalled.Provider.CallsOut);
        loan.ExpectIntact("before the blocked thread was back");

        commit.Return();
        Assert.Null(await Eventually.EndsAsync(passing));
        await stalled.ReturnedAsync();
        await stalled.GoesOnAsync(4, position: 4);
    }

    // The question goes out beside the commit that was given up, which keeps what it was lent.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_question_whether_the_master_leads_that_blocks_its_thread_is_given_up_and_the_write_is_settled_within_the_window()
    {
        await using var stalled = await OpenAsync();
        await stalled.Insert(1).WaitAsync(Bound);
        var commit = stalled.HoldNextCommit(arrived: true);
        var question = stalled.HoldNextQuestion(blocks: BlockedThreadEnum.Caller);
        var write = stalled.Insert(2, data: Data);
        await commit.BegunAsync();
        var loan = new CommitLoan(stalled.Provider);
        var passing = OwnThread.Run(() => stalled.Move(Attempt));
        await question.BlockedAsync();
        Assert.Null(await Eventually.EndsAsync(passing));
        Assert.NotNull(stalled.Pieces.Get(1L));
        Assert.Null(stalled.Pieces.Get(2L));
        Assert.False(write.IsCompleted);

        // The attempt of the question and the one more that the engine waits for it, inside the window.
        var arms = stalled.Clock.ArmCount;
        stalled.Move(Attempt);
        await stalled.PassOneMoreAttemptAsync();
        var paused = await stalled.DriveAsync(arms, () => write.IsCompleted, "The write was not settled.");
        Assert.InRange((2 * Attempt) + paused, TimeSpan.Zero, Recovery);
        Assert.Equal(2UL, (await stalled.ResultAsync(write)).Position.Sequence);
        await stalled.GoesOnAsync(3, position: 3);
        Assert.Equal(2, stalled.Provider.CallsOut);
        loan.ExpectIntact("before the blocked thread was back");

        question.Return();
        commit.Return();
        await stalled.ReturnedAsync();
        await stalled.GoesOnAsync(4, position: 4);
    }
}
