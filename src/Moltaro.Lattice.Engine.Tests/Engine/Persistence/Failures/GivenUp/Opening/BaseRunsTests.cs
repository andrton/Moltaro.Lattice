using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Opening;

// The runs that the reader of the base fills (BaseRuns), once the recovery has left them.
public sealed class BaseRunsTests
{
    // Released before it has ended, they would be filled after they were given back.
    [Fact]
    public async Task The_runs_of_the_base_wait_for_their_reader_also_when_a_callback_of_the_provider_throws_at_its_token()
    {
        await using var open = await StalledOpen.OfAStoreAsync();
        var row = open.Hold(OpenStepEnum.FirstRow);
        var budget = new MemoryBudget();
        var runs = new BaseRuns(open.Provider, budget, CancellationToken.None);
        var token = await row.BegunAsync();
        var thrown = false;
        await using var callback = token.Register(() =>
        {
            Volatile.Write(ref thrown, true);
            throw new InvalidOperationException("A callback of the provider failed.");
        });

        var disposing = runs.DisposeAsync().AsTask();
        await Eventually.HoldsAsync(() => Volatile.Read(ref thrown), "The disposal did not end the read of the base.");
        Assert.NotEqual(0, budget.Charged);
        await StalledMaster.ReturnAsync(row);

        Assert.Null(await Eventually.EndsAsync(disposing));
        Assert.Equal((0, 0L), (open.Provider.CallsOut, budget.Charged));
    }
}
