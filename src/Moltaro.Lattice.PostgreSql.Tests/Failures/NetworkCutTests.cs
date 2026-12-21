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
        var cut = false;
        try
        {
            var items = first.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));

            await server.CutNetworkAsync();
            cut = true;
            var since = Stopwatch.StartNew();
            while (await server.QueryAsync(PostgreSqlDatabase.StoreLockHeldOf("cut")) == "t")
            {
                Assert.True(since.Elapsed < Recovery, $"The server kept the session of the cut master for {since.Elapsed.TotalSeconds:F0} s.");
                await Task.Delay(500);
            }

            await server.RestoreNetworkAsync();
            cut = false;
            await using var second = await LatticeDatabase.OpenAsync(Options(Bounded(server.ConnectionString), "cut", Recovery));
            Assert.Equal(1, second.Set("Item").Get(Key(1))!.Get<int>("Quantity"));
        }
        finally
        {
            // A failure while the network is cut leaves it cut: it is restored first, so that the close is not a wait
            // on a dead path. What the cut master's close reports is not this test's claim, and never takes the place
            // of its failure.
            if (cut)
            {
                await Record.ExceptionAsync(server.RestoreNetworkAsync);
            }

            await Record.ExceptionAsync(() => first.DisposeAsync().AsTask());
        }
    }

    // A master on the cut server waits for no connection longer than a few seconds.
    private static string Bounded(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Timeout = 5 }.ConnectionString;
}
