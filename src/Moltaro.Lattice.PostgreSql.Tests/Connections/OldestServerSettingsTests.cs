using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Connections;

// PostgreSQL 14, the oldest server the provider supports (docs/guide/hosting.md), has every setting the provider asks
// for but transaction_timeout, which comes with PostgreSQL 17: a store opens there, and its connection has each of the
// others as the provider asks for it.
public sealed class OldestServerSettingsTests
{
    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public async Task On_PostgreSQL_14_a_store_opens_and_its_connection_has_every_pinned_and_TCP_setting_that_the_server_has()
    {
        await using var server = await PostgreSqlContainer.StartAsync(image: "postgres:14");
        await (await LatticeDatabase.OpenAsync(Options(server.ConnectionString, "oldest"))).DisposeAsync();
        await SeenSettings.WatchAsync(server.ConnectionString, "oldest");

        await using (var master = await LatticeDatabase.OpenAsync(Options(server.ConnectionString, "oldest")))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
        }

        var seen = await SeenSettings.ReadAsync(server.ConnectionString, "oldest");
        Assert.Contains(seen, row => row.At == "control");
        Assert.False(await SeenSettings.HasTransactionTimeoutAsync(server.ConnectionString));
        SeenSettings.AssertSeen(seen, SeenSettings.Pinned, transactionTimeout: false);
        SeenSettings.AssertSeen(seen, SeenSettings.TcpDefaults, transactionTimeout: false);
    }
}
