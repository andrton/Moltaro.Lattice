using System.Buffers;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// A call for the base that was given up takes its connection with it. The next one counts itself first, and that shuts out what
// the call can still do (docs/design/checkpoint-and-load.md, "Base in PostgreSQL").
public sealed class CountedConnectionTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // Without the count the late save would take effect, and the next one would be refused for it: of two that know the same count
    // one is made. Behind that next one it is LateBaseSaveProbes.
    [PostgreSqlFact]
    public async Task A_save_given_up_that_arrives_once_the_next_connection_has_counted_changes_nothing_and_the_next_save_is_made()
    {
        const string Store = "late_save_counted";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(Provider(proxy, Store), async (session, token) =>
        {
            await SessionUse.CommitNextAsync(session, 0, token);
            await SaveAsync(session, 10, token);
            proxy.StallLast();
            await GiveUpSaveAsync(proxy, session, token);

            // The read opens the next connection and is itself no transaction of the base.
            await foreach (var entry in session.ReadJournalAsync(0, 1, token))
            {
                Assert.Equal(1UL, entry.Sequence);
            }

            await proxy.ReleaseAsync();
            await Eventually.HoldsAsync(async _ => await ProcessesAsync(Store) == 2, "The connection of the save that was given up did not end.");
            Assert.Equal([10], Assert.Single(await ProviderBase.ReadAsync(session, token)));

            await SaveAsync(session, 20, token);
            Assert.Equal([20], Assert.Single(await ProviderBase.ReadAsync(session, token)));
        }, create: true);
    }

    // A save whose connection the proxy holds, given up there. Once the driver has left that connection, all that it sent is held
    // and its cancel request, which the proxy refused, comes no more.
    private static async Task GiveUpSaveAsync(NetworkProxy proxy, ILatticePersistenceSession session, CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var save = SaveAsync(session, 99, attempt.Token);
        await Eventually.HoldsAsync(() => save.IsCompleted || proxy.HeldBytes > 0, "The proxy held nothing of the save.");
        await attempt.CancelAsync();
        Assert.NotNull(await Eventually.EndsAsync(save));
        await Eventually.HoldsAsync(() => proxy.Abandoned == 1, "The driver did not leave the connection of the save.");
        proxy.Restore();
    }

    // The one row of the base, with the image given.
    private static Task SaveAsync(ILatticePersistenceSession session, byte image, CancellationToken token) => session.SaveBaseAsync(default,
        new[] { new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new[] { image })) }, ProgressReports.Ignored, token).AsTask();

    // The server knows the processes of the session by the name of its store.
    private static LatticePostgreSqlProvider Provider(NetworkProxy proxy, string store) =>
        new(new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { ApplicationName = store }.ConnectionString, store);

    private Task<long> ProcessesAsync(string store) => database.AskAsync<long>(
        $"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{store}' AND datname = current_database()");
}
