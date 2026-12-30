using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// A store that lost the commit an open made of the admission state alone, as after a failover to a standby that had
// not received it: no receipt, no journal entry and no root ID changed, only the admission state and the count of
// commits. The master that saw it confirmed no longer leads that store, and faults at its next check.
public sealed class LostStateCommitProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_master_whose_store_lost_the_commit_of_its_open_faults_at_its_next_check()
    {
        const string store = "lost_open_commit";
        await using (var first = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store)))
        {
            var items = first.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
        }

        await using var standby = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => standby.OpenAsync());
        await ExecuteAsync(standby, $"CREATE TEMP TABLE control_before AS SELECT * FROM {store}.control");

        await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store,
            interval: TimeSpan.FromMilliseconds(200))))
        {
            await ExecuteAsync(standby, $"""
                BEGIN;
                DELETE FROM {store}.control;
                INSERT INTO {store}.control SELECT * FROM control_before;
                COMMIT
                """);

            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted,
                "The master did not fault at its next check.");
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1 }, await StoredAsync(database.ConnectionString, store));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
