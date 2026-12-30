using Moltaro.Lattice.TestNode;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Processes;

public sealed class KilledMasterTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_new_process_takes_over_the_complete_store_after_the_master_is_killed()
    {
        await using var master = Start("create", "inventory");
        var original = await master.ReadAsync<MasterReport>();
        await DurableOpening.RefusedAsync(database.Provider("inventory"), "inventory");
        await KillAndWaitAsync(master);

        await using var successor = new Node("reopen", database.ConnectionString, "inventory");
        RestartTests.AssertSameStore(original, await successor.ReadAsync<MasterReport>());
    }

    [PostgreSqlFact]
    public async Task Killing_the_initializer_after_commit_before_Ready_preserves_the_complete_catalog()
    {
        await using var initializer = Start("interrupt", "initializing");
        var committed = await initializer.ReadAsync<byte[]>();
        await DurableOpening.RefusedAsync(database.Provider("initializing"), "initializing");
        await KillAndWaitAsync(initializer);

        await using var successor = new Node("reopen", database.ConnectionString, "initializing");
        var reopened = await successor.ReadAsync<MasterReport>();
        Assert.Equal(committed, reopened.Catalog);
        Assert.Equal(DurableSchema.Saved(DurableSchema.Compile()), reopened.Schema);
    }

    [PostgreSqlFact]
    public async Task A_master_killed_between_the_saves_of_a_checkpoint_reopens_exactly_with_the_writes_that_followed()
    {
        await using var master = Start("checkpoint", "between_saves");
        var written = await master.ReadAsync<MasterReport>();
        await KillAndWaitAsync(master);

        // The first save reached the base; the position never moved.
        await using (var observer = new NpgsqlConnection(database.ConnectionString))
        {
            await SystemPort.AskAsync(() => observer.OpenAsync());
            await using var saved = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM between_saves.base), (SELECT sequence FROM between_saves.base_position)
                """, observer);
            await using var row = await saved.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.InRange(row.GetInt64(0), 1, 2999);
            Assert.Equal(0m, row.GetDecimal(1));
        }

        await using var successor = new Node("reopen", database.ConnectionString, "between_saves");
        var reopened = await successor.ReadAsync<MasterReport>();
        RestartTests.AssertSameStore(written, reopened);
        Assert.Equal(3000, written.Items);
        Assert.Equal(written.Items, reopened.Items);
        Assert.Equal(written.Quantity, reopened.Quantity);
    }

    [PostgreSqlFact]
    public async Task A_master_killed_under_load_reopens_with_every_acknowledged_write_once_and_nothing_it_did_not_try()
    {
        var acknowledged = new List<int>();
        await using (var master = Start("load", "under_load"))
        {
            while (acknowledged.Count < 400)
            {
                acknowledged.Add(await master.ReadAsync<int>());
            }

            await KillAndWaitAsync(master);
        }

        await using var reopened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = database.Provider("under_load"),
        });
        var stored = reopened.Set("Item").Enumerate()
            .ToDictionary(item => item.Get<int>("Product"), item => item.Get<int>("Quantity"));
        Assert.All(acknowledged, product => Assert.Equal(product, stored[product]));
        Assert.All(stored, item => Assert.Equal(item.Key, item.Value));

        // Each writer inserts its products in order and waits for each, so what it stored is a prefix of them
        // with no gap.
        for (var writer = 1; writer <= LoadWriters.Writers; writer++)
        {
            var own = stored.Keys.Where(product => (product - writer) % LoadWriters.Writers == 0).Order().ToList();
            Assert.Equal(Enumerable.Range(0, own.Count).Select(index => writer + (index * LoadWriters.Writers)), own);
        }
    }

    private Node Start(string command, string store)
    {
        var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = "killed_master" };
        return new Node(command, settings.ConnectionString, store);
    }

    private async Task KillAndWaitAsync(Node master)
    {
        // A process exit can precede PostgreSQL observing that its session has gone.
        // Wait for that observation, then make exactly one attempt at takeover.
        await using var observer = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => observer.OpenAsync());
        await using var session = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM pg_stat_activity
                           WHERE datname = current_database() AND application_name = 'killed_master')
            """, observer);
        Assert.True((bool)(await session.ExecuteScalarAsync())!);
        await master.KillAsync();
        await Eventually.HoldsAsync(async limit => !(bool)(await session.ExecuteScalarAsync(limit))!,
            "PostgreSQL still saw the session of the killed master.");
    }
}
