using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes.Calls;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Opening;

// The runs that the reader of the base fills (BaseRuns), once the recovery has left them or is given up.
public sealed class BaseRunsTests
{
    // Released before it has ended, they would be filled after they were given back.
    [Fact]
    public async Task The_runs_of_the_base_wait_for_their_reader_also_when_a_callback_of_the_provider_throws_at_its_token()
    {
        await using var open = await StalledOpen.OfAStoreAsync();
        var row = open.Hold(OpenStepEnum.FirstRow);
        var budget = new MemoryBudget();
        var runs = new BaseRuns(open.Provider, budget, new CancellationTokenSource());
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

    // A provider can hold the thread that fires its token although its read has returned. The open would then end by its time and
    // not tell why the recovery failed.
    [Fact]
    public async Task The_runs_of_the_base_do_not_wait_for_a_callback_of_the_provider_at_its_token()
    {
        await using var open = await StalledOpen.OfAStoreAsync();
        var row = open.Hold(OpenStepEnum.FirstRow);
        var runs = new BaseRuns(open.Provider, new MemoryBudget(), new CancellationTokenSource());
        var token = await row.BegunAsync();
        using var callback = new HeldEngineCallback();
        _ = token.Register(callback.Hold);

        var disposing = runs.DisposeAsync().AsTask();
        await callback.ReachedAsync();
        await StalledMaster.ReturnAsync(row);

        Assert.Null(await Eventually.EndsAsync(disposing));
        Assert.False(callback.HasContinued, "The disposal waited until the callback of the provider had returned.");
    }

    // Once the token of the recovery has fired, the open may close the session, also while the thread that fires it stands still. A
    // provider can refuse a call beside a read whose token has not fired.
    [Fact]
    public async Task The_token_of_a_read_of_the_base_has_fired_as_soon_as_that_of_the_recovery_has()
    {
        await using var open = await StalledOpen.OfAStoreAsync();
        var row = open.Hold(OpenStepEnum.FirstRow);
        var call = new CancellationTokenSource();
        var runs = new BaseRuns(open.Provider, new MemoryBudget(), call);
        var token = await row.BegunAsync();

        // The callback registered last runs first, so it holds the thread before every other one.
        using var firing = new HeldEngineCallback();
        _ = call.Token.Register(firing.Hold);
        CallToken.Fire(call);
        var fired = token.IsCancellationRequested;
        firing.Release();
        await StalledMaster.ReturnAsync(row);

        Assert.Null(await Eventually.EndsAsync(runs.DisposeAsync().AsTask()));
        Assert.True(fired, "The provider still read the base with a token that had not fired once the recovery was given up.");
    }
}
