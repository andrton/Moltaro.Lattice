using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// What a commit was given stays lent to it until it returns, whatever becomes of the group and of the master meanwhile
// (ILatticePersistenceSession). Nothing of it is changed, used again or given back to the budget before.
public sealed class LentMemoryTests
{
    // Larger than what else a write charges.
    private const int Data = 256 * 1024;

    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(AfterwardsEnum.Settled)]
    [InlineData(AfterwardsEnum.SentAgain)]
    [InlineData(AfterwardsEnum.Faulted)]
    [InlineData(AfterwardsEnum.Closed)]
    public async Task Every_byte_given_to_a_commit_is_as_it_was_until_the_call_returns(AfterwardsEnum afterwards)
    {
        await using var stalled = await OpenAsync();
        var (call, writes) = await SendGroupAsync(stalled, arrived: afterwards == AfterwardsEnum.Settled);
        var loan = new CommitLoan(stalled.Provider);
        await stalled.BringAboutAsync(afterwards);
        foreach (var write in writes)
        {
            await Eventually.EndsAsync(write);
        }

        // The master, or another one of the process, goes on and takes memory of its own.
        await using var other = await OpenAsync();
        var user = afterwards is AfterwardsEnum.Settled or AfterwardsEnum.SentAgain ? stalled : other;
        for (var id = 10; id < 20; id++)
        {
            await user.Insert(id, data: Data).WaitAsync(Bound);
        }

        await stalled.ReturnedAsync(but: 1);
        loan.ExpectIntact($"before the call returned: {afterwards}");
        call.Return();
        await stalled.ReturnedAsync();
    }

    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(AfterwardsEnum.Settled)]
    [InlineData(AfterwardsEnum.SentAgain)]
    [InlineData(AfterwardsEnum.Faulted)]
    public async Task The_charge_of_what_was_given_to_a_commit_is_back_once_the_call_has_returned_and_not_before(AfterwardsEnum afterwards)
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived: afterwards == AfterwardsEnum.Settled);
        var write = stalled.Insert(1, data: Data);
        await call.BegunAsync();
        var length = new CommitLoan(stalled.Provider).EffectsLength;
        Assert.True(length >= Data, $"The commit was given only {length} bytes of entries.");
        await stalled.BringAboutAsync(afterwards);
        await Eventually.EndsAsync(write);

        // The turn of the group has ended, or the session of the master that ended is let go, and with it all that they let go.
        if (afterwards == AfterwardsEnum.Faulted)
        {
            await Eventually.HoldsAsync(() => stalled.Provider.CloseCalls == 1, "The master that ended did not let its store go.");
            await stalled.ReturnedAsync(but: 1);
        }
        else
        {
            await stalled.Insert(2).WaitAsync(Bound);
        }

        var charged = stalled.Master.Budget.Charged;
        call.Return();
        await stalled.ReturnedAsync();
        await Eventually.HoldsAsync(() => stalled.Master.Budget.Charged <= charged - length,
            () => $"The call returned, and the master holds {stalled.Master.Budget.Charged} bytes after {charged}: the {length} bytes of its entries were given back before, or never.");
    }

    // The close gives everything back but what the call was lent, and the return of the call the rest.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task After_a_close_nothing_but_what_was_given_to_a_commit_is_charged_and_nothing_once_the_call_has_returned()
    {
        await using var stalled = await OpenAsync();
        var call = stalled.HoldNextCommit(arrived: false);
        var write = stalled.Insert(1, data: Data);
        await call.BegunAsync();
        await stalled.BringAboutAsync(AfterwardsEnum.Closed);
        await Eventually.EndsAsync(write);
        Assert.InRange(stalled.Master.Budget.Charged, 0, 2 * Data);

        call.Return();
        await stalled.ReturnedAsync();
        await Eventually.HoldsAsync(() => stalled.Master.Budget.Charged == 0,
            () => $"The closed master still charges {stalled.Master.Budget.Charged} bytes once its call has returned.");
    }

    // A commit of three writes, one of them refused as a duplicate, that does not return.
    private static async Task<(StuckCall Call, Task[] Writes)> SendGroupAsync(StalledMaster stalled, bool arrived)
    {
        const int Writes = 3;
        var provider = stalled.Provider;
        var call = stalled.Stuck("a commit of three writes");
        await stalled.Insert(1).WaitAsync(Bound);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var blocker = stalled.Insert(4);
        await held.ReachedAsync(blocker);
        Task[] writes = [stalled.Insert(2, data: Data), stalled.Insert(1), stalled.Insert(3)];
        await Eventually.HoldsAsync(() => stalled.Master.Counters.QueuedWrites == 1 + Writes, "The group did not come together.");
        provider.Committing = arrived ? null : HoldAsync;
        provider.Answering = arrived ? HoldAsync : null;
        held.Release();
        await blocker.WaitAsync(Bound);
        await call.BegunAsync();
        Assert.Equal(Writes, provider.Lent.Decisions.Length);
        return (call, writes);

        Task HoldAsync(CancellationToken cancellationToken)
        {
            if (provider.Lent.Decisions.Length != Writes)
            {
                return Task.CompletedTask;
            }

            (provider.Committing, provider.Answering) = (null, null);
            return call.HoldAsync(cancellationToken);
        }
    }
}
