using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Opening;

// A recovery that was given up, and whose thread comes to the data of the instance only once the close has let go of it.
public sealed class LateRecoveryTests
{
    // What such a recovery throws reaches nobody, so the test makes the call itself, with a token that has fired. The close waits
    // for its session: the tables are gone, and the budget still gives the recovery the scratch that it takes before them.
    [Fact]
    public async Task A_recovery_given_up_that_comes_to_the_tables_after_the_close_let_go_of_them_ends_by_its_token()
    {
        await using var open = await StalledOpen.OfAStoreAsync();
        open.Begin();
        Assert.Null(await Eventually.EndsAsync(open.Opening));
        var parts = open.Master.Parts!;
        var unsaved = new UnsavedChanges(parts.Arena.Budget, TimeProvider.System, journalBytes: 1);
        var releasing = open.HoldClose();
        open.End(OpenEndingEnum.Close);
        await releasing.BegunAsync();

        // For longer than the test waits, so that a recovery that does not end is not taken for one that did.
        var recovery = DurableRecovery.RecoverAsync(open.Provider, parts, unsaved,
            new CancellationToken(canceled: true), 2 * Bound, TimeProvider.System);

        Assert.IsAssignableFrom<OperationCanceledException>(await Eventually.EndsAsync(recovery));
        await StalledMaster.ReturnAsync(releasing);
        Assert.Null(await Eventually.EndsAsync(open.Master.CloseAsync().AsTask()));
        open.ExpectNothingLeft();
    }
}
