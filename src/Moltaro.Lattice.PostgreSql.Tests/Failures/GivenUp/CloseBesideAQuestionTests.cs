using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// A close that meets the check of the leadership on its way ends the question by its token, and the driver ends the connection
// behind it. That connection holds the store, so the close waits for its end (ILatticePersistenceSession.CloseAsync).
public sealed class CloseBesideAQuestionTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_master_closed_while_it_asks_a_healthy_store_whether_it_leads_leaves_the_store_free_for_an_open_at_once()
    {
        const string Store = "closed_asking";
        await using var proxy = new NetworkProxy(database.ConnectionString);

        // Only the close ends the question.
        await using var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, Store, interval: TimeSpan.FromMilliseconds(200),
            attempt: TestWait.Bound));
        proxy.HoldReplies();
        await Eventually.HoldsAsync(() => proxy.HeldReplies == 1, "The master did not ask whether it leads.");

        // The driver ends the connection only once its cancel request has its answer.
        proxy.HoldNext();
        var closing = OwnThread.Run(() => master.CloseAsync());
        await Eventually.HoldsAsync(() => closing.IsCompleted || proxy.HeldBytes > 0, "The driver sent no cancel request.");
        Assert.True(await database.StoreLockHeldAsync(Store), "The connection of the question had ended.");
        Assert.False(closing.IsCompleted, "The close ended while a connection of the master held the store.");

        await proxy.ReleaseNextAsync();
        Assert.Null(await Eventually.EndsAsync(closing));
        await using (await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, Store)))
        {
            proxy.ReleaseReplies();
        }
    }
}
