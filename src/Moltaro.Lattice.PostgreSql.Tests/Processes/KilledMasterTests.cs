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

    [PostgreSqlFact(Skip = SavedBase.NotBuilt)]
    public async Task A_master_killed_between_the_saves_of_a_checkpoint_reopens_exactly_with_the_writes_that_followed()
    {
        await using var master = Start("checkpoint", "between_saves");
        var written = await master.ReadAsync<MasterReport>();
        await KillAndWaitAsync(master);

        // The first save reached the base; the position never moved.
        await using (var observer = new NpgsqlConnection(database.ConnectionString))
        {
            await observer.OpenAsync();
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
