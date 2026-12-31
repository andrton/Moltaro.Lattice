using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// Another master opens the store while the first one waits for a call that does not return, as on a network that is silent
// for the first one alone, and changes an entity. The first one may answer the old value until it knows that it has lost
// its store, and never after that.
public sealed class ReplacedMasterTests
{
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replaced_master_answers_no_old_value_once_an_attempt_and_a_recovery_wait_have_passed_and_an_interval_more_when_idle(bool idle)
    {
        await using var stalled = await OpenAsync(checks: idle);
        await stalled.Insert(1).WaitAsync(Bound);

        // Both calls stall just after the first master had its store.
        var call = idle ? stalled.Stuck("the check of the leadership") : stalled.HoldNextCommit(arrived: false);
        var write = Task.CompletedTask;
        if (idle)
        {
            stalled.Provider.Confirming = async cancellationToken =>
            {
                stalled.TakeStoreAway();
                await call.HoldAsync(cancellationToken);
                return true;
            };
            stalled.Move(Interval);
        }
        else
        {
            stalled.TakeStoreAway();
            write = stalled.Insert(2);
        }

        await call.BegunAsync();
        await using var second = await DurableMaster.OpenAsync(stalled.Provider.Copy());
        await second.Set<PieceSchema.Piece>().ReplaceAsync(PieceSchema.Of(1, 9)).AsTask().WaitAsync(Bound);
        Assert.Equal(4, stalled.Pieces.Get(1L)!.Name.Length);

        // The window begins now. An idle master still waits for its question then, a writing one has given its commit up.
        var arms = stalled.Clock.ArmCount;
        var moved = TimeSpan.Zero;
        stalled.Move(Attempt);
        await stalled.WindowBeginsAsync();
        if (idle)
        {
            await stalled.PassOneMoreAttemptAsync();
            moved = Attempt + await stalled.DriveAsync(arms, () => stalled.Asked > 0, "The master did not ask its store again.");
        }
        else
        {
            await stalled.AskedAsync(0, "once the commit was given up");
        }

        stalled.Move(Recovery - moved);
        await stalled.FaultsAsync("once the time of a replaced master had passed");
        await Eventually.EndsAsync(write);
        Assert.Equal(9, second.Set<PieceSchema.Piece>().Get(1L)!.Name.Length);
    }
}
