using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// A close that meets the check of the leadership on its way ends the question by its token, and the driver ends the connection
// behind it. That connection holds the store, so the close waits for its end (ILatticePersistenceSession.CloseAsync).
public sealed class CloseBesideAQuestionTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_close_that_cuts_the_question_whether_the_master_leads_ends_with_its_connection_and_the_store_is_free_a_moment_later()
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
        await Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync(Store), "The store was still held after the close.");
        await using (await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, Store)))
        {
            proxy.ReleaseReplies();
        }
    }
}
