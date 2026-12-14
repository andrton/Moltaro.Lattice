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
        var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = "killed_master" };
        await using var master = new Node("create", settings.ConnectionString, "inventory");
        var original = await master.ReadAsync<MasterReport>();
        await DurableOpening.RefusedAsync(database.Provider("inventory"), "inventory");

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

        await using var successor = new Node("reopen", database.ConnectionString, "inventory");
        RestartTests.AssertSameStore(original, await successor.ReadAsync<MasterReport>());
    }
}
