using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A call that returns in the very moment in which the engine stops waiting for it, just before and just after: whichever
// comes first, each caller gets one outcome, and it is what the store holds.
public sealed class ReturnAtTheEndTests
{
    private static readonly TimeSpan Late = TimeSpan.FromMilliseconds(1);

    // The attempt ends. Before it the answer counts; from then on the receipt settles the group. The caller cannot tell.
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(MomentEnum.Before, true)]
    [InlineData(MomentEnum.Before, false)]
    [InlineData(MomentEnum.At, true)]
    [InlineData(MomentEnum.At, false)]
    [InlineData(MomentEnum.After, true)]
    [InlineData(MomentEnum.After, false)]
    public async Task A_commit_that_returns_around_the_end_of_its_attempt_is_published_once_and_its_caller_gets_one_success(MomentEnum moment, bool arrived)
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived);
        var write = stalled.Insert(1);
        await call.BegunAsync();
        await EndAsync(stalled, call, moment, Attempt, ends: write);

        Assert.Equal((stalled.Ids[0], 1UL), Outcome(await stalled.ResultAsync(write)));
        await stalled.ReturnedAsync();
        await stalled.GoesOnAsync(2, position: 2);
        if (moment == MomentEnum.Before)
        {
            Assert.Equal(0, stalled.Provider.Confirmations);
            Assert.Equal(2, stalled.Provider.Commits.Count);
        }
    }

    // The window ends, and with it the master. The commit counts for nothing by then, however it ends.
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(MomentEnum.Before, true)]
    [InlineData(MomentEnum.Before, false)]
    [InlineData(MomentEnum.At, true)]
    [InlineData(MomentEnum.At, false)]
    [InlineData(MomentEnum.After, true)]
    [InlineData(MomentEnum.After, false)]
    public async Task A_commit_that_returns_around_the_end_of_the_window_leaves_its_caller_with_an_unknown_outcome_that_a_reopen_settles(
        MomentEnum moment, bool succeeds)
    {
        await using var stalled = await OpenAsync();
        var clock = stalled.Master.Parts!.Clock;
        var call = stalled.Stuck("a commit that does not arrive before the window ends");
        stalled.Provider.Committing = async cancellationToken =>
        {
            stalled.Provider.Committing = null;
            await call.HoldAsync(cancellationToken);
            if (!succeeds)
            {
                throw new LatticeException(LatticeErrorEnum.Unavailable, "The store rolled the commit back.");
            }
        };
        stalled.TakeStoreAway();
        var write = stalled.Insert(1);
        await stalled.GiveUpAsync(call);
        await stalled.AskedAsync(0, "once the commit was given up");
        await stalled.PausesAsync();
        await EndAsync(stalled, call, moment, Recovery);

        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[0]);
        await stalled.FaultsAsync("at the end of its window");
        await stalled.ReturnedAsync();
        Assert.Equal(0UL, clock.Sequence);
        await stalled.CloseAsync();
        await stalled.ExpectAfterReopenAsync(stalled.Ids[0], key: 1, committed: succeeds);
    }

    // The question succeeds as the window ends: the master leads and the write is published, or it has ended and the write
    // is in doubt. Never one of each.
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(MomentEnum.Before)]
    [InlineData(MomentEnum.At)]
    [InlineData(MomentEnum.After)]
    public async Task A_question_that_is_answered_around_the_end_of_the_window_decides_the_master_and_its_write_alike(MomentEnum moment)
    {
        await using var stalled = await OpenAsync();
        var commit = stalled.HoldNextCommit(arrived: true);
        stalled.TakeStoreAway();
        var write = stalled.Insert(1);
        await stalled.GiveUpAsync(commit);
        await stalled.AskedAsync(0, "once the commit was given up");
        await stalled.PausesAsync();

        // Asked one step before the end of the window, so its own attempt does not end first.
        var question = stalled.HoldNextQuestion("the last question of the window", ignoresToken: false);
        stalled.Move(Recovery - Step);
        await question.BegunAsync();
        await EndAsync(stalled, question, moment, Step, ends: write, others: 1);

        var failure = await Eventually.EndsAsync(write);
        Assert.True(moment != MomentEnum.Before || failure is null, $"The answer came inside the window and did not count: {failure}");
        stalled.ReturnStore();
        if (failure is null)
        {
            Assert.Equal((stalled.Ids[0], 1UL), Outcome(await write));
            await stalled.GoesOnAsync(2, position: 2);
        }
        else
        {
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(failure).Error);
            await stalled.FaultsAsync("although it told its caller that the outcome is unknown");
        }

        await stalled.CloseAsync();
        await stalled.ExpectAfterReopenAsync(stalled.Ids[0], key: 1, committed: true);
    }

    private static (LatticeOperationId Id, ulong Sequence) Outcome(LatticeWriteResult result) => (result.OperationId, result.Position.Sequence);

    // The call returns and the time passes, in the order given. At: both at once, each on a thread of its own. ends: what ends
    // with a call that returns in time, which shows that the engine has seen its answer before the rest of the time passes.
    // others: the calls that stay out.
    private static async Task EndAsync(StalledMaster stalled, StuckCall call, MomentEnum moment, TimeSpan time, Task? ends = null, int others = 0)
    {
        switch (moment)
        {
            case MomentEnum.Before:
                stalled.Move(time - Late);
                call.Return();
                await stalled.ReturnedAsync(others);
                if (ends is not null)
                {
                    await Eventually.EndsAsync(ends);
                }

                stalled.Move(Late);
                break;

            case MomentEnum.At:
                stalled.Move(time - Late);
                using (var together = new Barrier(2))
                {
                    var returning = OwnThread.Run(() =>
                    {
                        together.SignalAndWait(Bound);
                        call.Return();
                    });
                    var passing = OwnThread.Run(() =>
                    {
                        together.SignalAndWait(Bound);
                        stalled.Move(Late);
                    });
                    await Task.WhenAll(returning, passing).WaitAsync(Bound);
                }

                break;

            default:
                stalled.Move(time);
                call.Return();
                break;
        }
    }
}
