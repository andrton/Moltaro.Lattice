using Moltaro.Lattice.TestNode;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Processes;

public sealed class RestartTests
{
    [PostgreSqlFact]
    public async Task Each_store_keeps_its_own_identity_history_and_complete_catalog_across_server_and_process_restart()
    {
        await using var server = await PostgreSqlContainer.StartAsync();
        var original = await OpenBothAsync(server.ConnectionString, "create");
        Assert.NotEqual(original.Inventory.DatabaseId, original.Orders.DatabaseId);
        Assert.NotEqual(original.Inventory.Position, original.Orders.Position);

        await server.RestartAsync();

        var reopened = await OpenBothAsync(server.ConnectionString, "reopen");
        AssertSameStore(original.Inventory, reopened.Inventory);
        AssertSameStore(original.Orders, reopened.Orders);
    }

    private static async Task<(MasterReport Inventory, MasterReport Orders)> OpenBothAsync(
        string connectionString, string command)
    {
        await using var inventory = new Node(command, connectionString, "inventory");
        await using var orders = new Node(command, connectionString, "orders");
        var first = await inventory.ReadAsync<MasterReport>();
        var second = await orders.ReadAsync<MasterReport>();

        await DurableOpening.RefusedAsync(new LatticePostgreSqlProvider(connectionString, "inventory"), "inventory");
        await DurableOpening.RefusedAsync(new LatticePostgreSqlProvider(connectionString, "orders"), "orders");

        Assert.NotEqual(Guid.Empty, first.DatabaseId);
        Assert.NotEqual(Guid.Empty, second.DatabaseId);
        Assert.Equal(DurableSchema.Saved(DurableSchema.Compile()), first.Schema);
        Assert.Equal(first.Schema, second.Schema);
        return (first, second);
    }

    internal static void AssertSameStore(MasterReport expected, MasterReport actual)
    {
        Assert.Equal(expected.DatabaseId, actual.DatabaseId);
        Assert.Equal(expected.Position, actual.Position);
        Assert.Equal(expected.Schema, actual.Schema);
        Assert.Equal(expected.Catalog, actual.Catalog);
    }
}
