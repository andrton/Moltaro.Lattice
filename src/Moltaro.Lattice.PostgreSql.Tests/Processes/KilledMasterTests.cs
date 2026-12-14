using Moltaro.Lattice.TestNode;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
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
        await observer.OpenAsync();
        await using var session = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM pg_stat_activity
                           WHERE datname = current_database() AND application_name = 'killed_master')
            """, observer);
        Assert.True((bool)(await session.ExecuteScalarAsync())!);
        await master.KillAsync();
        using var limit = new CancellationTokenSource(TestWait.Bound);
        while ((bool)(await session.ExecuteScalarAsync(limit.Token))!)
        {
            await Task.Delay(10, limit.Token);
        }
    }
}
