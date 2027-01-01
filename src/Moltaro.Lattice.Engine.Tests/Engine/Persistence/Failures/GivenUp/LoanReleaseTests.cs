using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A call given up that returns late leaves nothing behind: nobody holds what it was given, and its failure is no exception
// that nobody observed, on which an application may stop.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class LoanReleaseTests
{
    private const string Failure = "The store refused a call that was given up.";

    [Fact]
    public async Task What_a_commit_was_given_is_let_go_once_the_call_returns_after_the_close()
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(1, data: 256 * 1024);
        await CloseWhileOutAsync(stalled, call);
        await Eventually.EndsAsync(write);

        var arrays = CommitLoan.ArraysOf(stalled.Provider);
        Assert.True(arrays.Length >= 4, "The commit was given fewer arrays than its state, its decisions, an outcome and an entry.");
        call.Return();
        await stalled.ReturnedAsync();
        await CollectAsync(arrays);
        Assert.DoesNotContain(arrays, array => array.IsAlive);
    }

    // The call holds what it was lent and nothing else of the database, which may be large and whose master may be opened again.
    // Neither does the thread that it blocks.
    [Theory]
    [InlineData(BlockedThreadEnum.None)]
    [InlineData(BlockedThreadEnum.Caller)]
    public async Task A_closed_master_is_let_go_while_its_commit_is_still_out(BlockedThreadEnum blocks)
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived: false, blocks);
        var write = stalled.Insert(1, data: 256 * 1024);
        await call.BegunAsync();
        var held = PartsOf(stalled.Master);
        await CloseWhileOutAsync(stalled, call);
        await Eventually.EndsAsync(write);

        await CollectAsync(held);
        Assert.DoesNotContain(held, part => part.IsAlive);
        Assert.Equal(1, stalled.Provider.CallsOut);
    }

    // As the two above, for a save of the base.
    [Fact]
    public async Task What_a_save_was_given_is_let_go_once_the_call_returns_after_the_close()
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var save = await CloseWhileSavingAsync(stalled, BlockedThreadEnum.None);

        var arrays = SaveLoan.ArraysOf(stalled.Provider);
        Assert.True(arrays.Length >= 4, "The save was given fewer arrays than its removals, its roots, a key and an image.");
        await ReturnAsync(save);
        await CollectAsync(arrays);
        Assert.DoesNotContain(arrays, array => array.IsAlive);
    }

    [Theory]
    [InlineData(BlockedThreadEnum.None)]
    [InlineData(BlockedThreadEnum.Caller)]
    public async Task A_closed_master_is_let_go_while_its_save_is_still_out(BlockedThreadEnum blocks)
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var held = PartsOf(stalled.Master);
        await CloseWhileSavingAsync(stalled, blocks);

        await CollectAsync(held);
        Assert.DoesNotContain(held, part => part.IsAlive);
        Assert.Equal(1, stalled.Provider.BaseCallsOut);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_failure_of_a_commit_that_was_given_up_leaves_no_unobserved_exception(bool closed)
    {
        await using var stalled = await OpenAsync();
        await UnobservedFailures.ExpectNoneAsync(Failure, async () =>
        {
            var call = stalled.HoldNextCommit(arrived: false);
            var write = stalled.Insert(1);
            if (closed)
            {
                await CloseWhileOutAsync(stalled, call);
            }
            else
            {
                await stalled.GiveUpAsync(call);
            }

            await Eventually.EndsAsync(write);
            call.Fail(new LatticeException(LatticeErrorEnum.Unavailable, Failure));
            await stalled.ReturnedAsync();
        });
    }

    // As above, for a call that is not a commit.
    [Fact]
    public async Task The_failure_of_a_question_that_was_given_up_leaves_no_unobserved_exception()
    {
        await using var stalled = await OpenAsync();
        await UnobservedFailures.ExpectNoneAsync(Failure, async () =>
        {
            var question = stalled.HoldNextQuestion();
            stalled.LoseNextAnswer();
            var write = stalled.Insert(1);
            await question.BegunAsync();
            var arms = stalled.Clock.ArmCount;
            stalled.Move(Attempt);
            await stalled.PassOneMoreAttemptAsync();
            await stalled.DriveAsync(arms, () => write.IsCompleted, "The group was not settled.");
            question.Fail(new LatticeException(LatticeErrorEnum.Unavailable, Failure));
            await stalled.ReturnedAsync();
        });
    }

    [Theory]
    [InlineData(BaseCallKindEnum.Save)]
    [InlineData(BaseCallKindEnum.Move)]
    public async Task The_failure_of_a_call_for_the_base_that_was_given_up_leaves_no_unobserved_exception(BaseCallKindEnum kind)
    {
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        await UnobservedFailures.ExpectNoneAsync(Failure, async () =>
        {
            var call = stalled.HoldNextBaseCall(kind);
            await stalled.ResultAsync(stalled.Insert(1));
            await stalled.FailCheckpointAsync(call, failures: 1);
            call.Fail(new LatticeException(LatticeErrorEnum.Unavailable, Failure));
            await Eventually.HoldsAsync(() => stalled.Provider.BaseCallsOut == 0, "The call for the base did not return.");
        });
    }

    // As a driver that cannot send its cancel request.
    [Fact]
    public async Task What_a_provider_throws_at_the_token_of_a_commit_leaves_no_unobserved_exception()
    {
        await using var stalled = await OpenAsync();
        await UnobservedFailures.ExpectNoneAsync(Failure, async () =>
        {
            var thrown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = stalled.HoldNextCommit(arrived: false);
            var write = stalled.Insert(1);
            var token = await call.BegunAsync();
            token.Register(() =>
            {
                thrown.SetResult();
                throw new InvalidOperationException(Failure);
            });
            await stalled.GiveUpAsync(call);
            await thrown.Task.WaitAsync(Bound);
            Assert.Equal(1UL, (await stalled.ResultAsync(write)).Position.Sequence);
            call.Return();
            await stalled.ReturnedAsync();
        });
    }

    // The parts of the open database and its coordinator. Not inlined, so that no frame of the test keeps one.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] PartsOf(EngineDatabase master) => [new(master.Parts), new(master.Parts!.Coordinator), new(master.Parts.Roots)];

    private static async Task CollectAsync(WeakReference[] held)
    {
        for (var collection = 0; collection < 10 && held.Any(one => one.IsAlive); collection++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    // The checkpoint of a write that removes a piece and stores another does not return, and the master is closed beside it.
    private static async Task<StuckCall> CloseWhileSavingAsync(StalledMaster stalled, BlockedThreadEnum blocks)
    {
        await stalled.ResultAsync(stalled.Insert(1));
        await Eventually.HoldsAsync(() => stalled.Provider.Head.BaseSequence == 1, "The first write was not saved.");
        var save = stalled.HoldNextBaseCall(BaseCallKindEnum.Save, blocks: blocks);
        var batch = stalled.Master.CreateWriteBatch();
        batch.Delete("Piece", 1L);
        batch.Insert(PieceSchema.Of(2, 4, data: 256 * 1024));
        await stalled.ResultAsync(batch.CommitAsync().AsTask());
        await save.BegunAsync();
        var closing = stalled.Master.CloseAsync().AsTask();
        await stalled.PassAttemptsAsync(() => closing.IsCompleted, "The close waits for the save");
        await closing.WaitAsync(Bound);
        return save;
    }

    private static async Task CloseWhileOutAsync(StalledMaster stalled, StuckCall call)
    {
        var closing = stalled.Master.CloseAsync().AsTask();
        await stalled.GiveUpAsync(call);
        await closing.WaitAsync(Bound);
    }
}
