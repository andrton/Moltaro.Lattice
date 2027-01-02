using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A provider that blocks a thread of the engine, as Npgsql does to whoever ends a connection while its cancel request is
// out. The thread is left behind with the call: every time, outcome and duty of a call given up is as without the block. The
// steps that a wrong engine would block run on threads of their own, so that the test fails and does not hang.
public sealed class BlockedThreadTests
{
    private const int Data = 64 * 1024;

    [Theory]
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
    [Fact]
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

    // The pool is the application's too, and it gives a new thread only after a while. So a provider may block in the callback of
    // its token, as long as its driver waits for the answer to a cancel request, and no work waits behind it.
    [Fact]
    public async Task The_token_of_a_call_given_up_fires_on_a_thread_that_is_not_one_of_the_pool()
    {
        await using var stalled = await OpenAsync();
        await stalled.Insert(1).WaitAsync(Bound);
        var commit = stalled.HoldNextCommit(arrived: true);
        var question = stalled.HoldNextQuestion();
        var write = stalled.Insert(2);

        var ofTheCommit = FiresOnThePool(await commit.BegunAsync());
        stalled.Move(Attempt);
        Assert.False(await ofTheCommit.WaitAsync(Bound), "The token of the commit fired on a thread of the pool.");

        var ofTheQuestion = FiresOnThePool(await question.BegunAsync());
        stalled.Move(Attempt);
        Assert.False(await ofTheQuestion.WaitAsync(Bound), "The token of the question fired on a thread of the pool.");

        question.Return();
        Assert.Equal(2UL, (await stalled.ResultAsync(write)).Position.Sequence);
        await stalled.GoesOnAsync(3, position: 3);

        static Task<bool> FiresOnThePool(CancellationToken token)
        {
            var fired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => fired.SetResult(Thread.CurrentThread.IsThreadPoolThread));
            return fired.Task;
        }
    }

    // The commit starts on the thread on which its run began, or on which the provider ended the commit before it. Nothing of
    // the master is left on that thread.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_that_blocks_the_thread_it_starts_on_holds_up_neither_the_write_behind_it_nor_the_close(bool followsAnother)
    {
        await using var stalled = await OpenAsync();
        var before = stalled.HoldNextCommit(arrived: true);
        var first = stalled.Insert(1);
        await before.BegunAsync();
        if (!followsAnother)
        {
            before.Return();
            await stalled.WaitsAsync();
        }

        var commit = stalled.HoldNextCommit(arrived: false, BlockedThreadEnum.Caller);
        var write = stalled.Insert(2, data: Data);
        if (followsAnother)
        {
            await Eventually.HoldsAsync(() => stalled.Master.Counters.QueuedWrites == 2, "The write did not come behind the commit.");
        }

        var ending = OwnThread.Run(before.Return);
        await commit.BlockedAsync();
        var loan = new CommitLoan(stalled.Provider);
        var behind = stalled.Insert(3);
        Assert.Equal(1UL, (await stalled.ResultAsync(first)).Position.Sequence);

        var passing = OwnThread.Run(() => stalled.Move(Attempt));
        Assert.Equal(2UL, (await stalled.ResultAsync(write)).Position.Sequence);
        Assert.Equal(3UL, (await stalled.ResultAsync(behind)).Position.Sequence);
        Assert.Null(await Eventually.EndsAsync(passing));
        Assert.Equal(1, stalled.Provider.CallsOut);
        await stalled.CloseAsync();
        loan.ExpectIntact("before the blocked thread was back");

        commit.Return();
        Assert.Null(await Eventually.EndsAsync(ending));
        await stalled.ReturnedAsync();
    }

    // A call of the application returns to it, before its first wait too, also where it goes to the store for itself: for a
    // status, and for the rotation of the generation that a write finds due.
    [Theory]
    [InlineData(StoreCallKindEnum.Commit)]
    [InlineData(StoreCallKindEnum.RepeatLookup)]
    [InlineData(StoreCallKindEnum.StatusLookup)]
    [InlineData(StoreCallKindEnum.Rotation)]
    public async Task A_provider_that_blocks_its_caller_holds_up_no_thread_of_the_application(StoreCallKindEnum kind)
    {
        await using var stalled = await OpenAsync();
        await stalled.Insert(1).WaitAsync(Bound);
        await stalled.WaitsAsync();
        var call = stalled.Stuck(kind.ToString(), blocks: BlockedThreadEnum.Caller);
        (stalled.Provider.Committing, stalled.Provider.LookingUp) = (HoldAsync, HoldAsync);
        if (kind == StoreCallKindEnum.Rotation)
        {
            // The rotation of the master itself waits for its timer, which is not delivered.
            stalled.Clock.Advance(WriteCoordinator.GenerationDuration);
        }

        Task asked = Task.CompletedTask;
        var returned = OwnThread.Run(() =>
        {
            asked = Ask();
        });
        await call.BlockedAsync();
        Assert.Null(await Eventually.EndsAsync(returned));
        Assert.False(asked.IsCompleted, "The call of the application did not go to the store.");

        call.Return();
        Assert.Null(await Eventually.EndsAsync(asked));
        await stalled.ReturnedAsync();
        await stalled.GoesOnAsync(3, position: kind is StoreCallKindEnum.Commit or StoreCallKindEnum.Rotation ? 3UL : 2UL);

        Task HoldAsync(CancellationToken cancellationToken)
        {
            (stalled.Provider.Committing, stalled.Provider.LookingUp) = (null, null);
            return call.HoldAsync(cancellationToken);
        }

        Task Ask() => kind switch
        {
            StoreCallKindEnum.RepeatLookup => stalled.Pieces.InsertAsync(PieceSchema.Of(1, 4), stalled.Ids[0]).AsTask(),
            StoreCallKindEnum.StatusLookup => stalled.Master.GetOperationStatusAsync(stalled.Ids[0]).AsTask(),
            _ => stalled.Insert(2),
        };
    }

    // Each hand-over to another thread would cost every commit (Writes.Calls.StoreRun). The call that the test ends may end
    // before its caller waits for it, and then its run goes on on the pool: so not every commit has to begin where the one
    // before it ended.
    [Fact]
    public async Task While_the_store_answers_a_commit_starts_on_the_thread_that_asks_for_it_where_the_commit_before_it_ended()
    {
        const int Commits = 20;
        var (ended, asked, made, wentOn) = (0, 0, 0, 0);
        await using var stalled = await OpenAsync(beforeStoreCall: () => made = Environment.CurrentManagedThreadId);
        var commit = HoldNext();
        var write = stalled.Insert(1);
        for (var id = 2; id <= Commits; id++)
        {
            await commit.BegunAsync();
            Assert.Equal(asked, made);
            wentOn += asked == ended ? 1 : 0;

            var before = (Commit: commit, Write: write);
            commit = HoldNext();
            write = stalled.Insert(id);
            await OwnThread.Run(() =>
            {
                ended = Environment.CurrentManagedThreadId;
                before.Commit.Return();
            }).WaitAsync(Bound);
            await stalled.ResultAsync(before.Write);
        }

        await commit.BegunAsync();
        Assert.Equal(asked, made);
        Assert.True(wentOn > 0, "No commit began on the thread on which the one before it ended.");
        commit.Return();
        Assert.Equal((ulong)Commits, (await stalled.ResultAsync(write)).Position.Sequence);

        // The first thing that a call does on the thread that asks for it is to arm its attempt.
        StuckCall HoldNext()
        {
            stalled.Clock.OnNextTimer(() => asked = Environment.CurrentManagedThreadId);
            return stalled.HoldNextCommit(arrived: true);
        }
    }
}
