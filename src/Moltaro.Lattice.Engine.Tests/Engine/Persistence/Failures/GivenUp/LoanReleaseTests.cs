using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A call given up that returns late leaves nothing behind: nobody holds what it was given, and its failure is no exception
// that nobody observed, on which an application may stop.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class LoanReleaseTests
{
    private const string Failure = "The store refused a call that was given up.";

    [Fact(Skip = StalledCalls.NotGivenUpYet)]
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
        for (var collection = 0; collection < 10 && arrays.Any(array => array.IsAlive); collection++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }

        Assert.DoesNotContain(arrays, array => array.IsAlive);
    }

    [Theory(Skip = StalledCalls.NotGivenUpYet)]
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
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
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

    private static async Task CloseWhileOutAsync(StalledMaster stalled, StuckCall call)
    {
        var closing = stalled.Master.CloseAsync().AsTask();
        await stalled.GiveUpAsync(call);
        await closing.WaitAsync(Bound);
    }
}
