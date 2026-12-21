using System.Diagnostics;
using Moltaro.Lattice.TestSupport;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A network path that drops without closing: the server notices the dead client by the settings of the session and
// ends it, so the store is free again within PersistenceRecoveryTimeout. A proxy in user space cannot stand in for
// this, since its socket keeps answering for the server: the test cuts the network of a server of its own.
public sealed class NetworkCutTests
{
    private static readonly TimeSpan Recovery = TimeSpan.FromSeconds(30);

    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public async Task A_store_whose_network_drops_without_closing_is_free_within_the_recovery_timeout_and_another_master_opens_it()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Only a Linux Docker host routes to a container at its address on its network.");
        }

        await using var server = await PostgreSqlContainer.StartAsync(ownNetwork: true);
        var first = await LatticeDatabase.OpenAsync(Options(Bounded(server.ConnectionString), "cut", Recovery));
        try
        {
            var items = first.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));

            await server.CutNetworkAsync();
            var cut = Stopwatch.StartNew();
            while (await server.QueryAsync(PostgreSqlDatabase.StoreLockHeldOf("cut")) == "t")
            {
                Assert.True(cut.Elapsed < Recovery, $"The server kept the session of the cut master for {cut.Elapsed.TotalSeconds:F0} s.");
                await Task.Delay(500);
            }

            await server.RestoreNetworkAsync();
            await using var second = await LatticeDatabase.OpenAsync(Options(Bounded(server.ConnectionString), "cut", Recovery));
            Assert.Equal(1, second.Set("Item").Get(Key(1))!.Get<int>("Quantity"));
        }
        finally
        {
            await first.DisposeAsync();
        }
    }

    // A master on the cut server waits for no connection and no command longer than a few seconds.
    private static string Bounded(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Timeout = 5, CommandTimeout = 5 }.ConnectionString;
}
