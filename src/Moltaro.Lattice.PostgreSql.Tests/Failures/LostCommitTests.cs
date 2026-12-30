using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A store that no longer holds a commit its master saw confirmed, as after a failover of PostgreSQL to an
// asynchronous standby that had not received it: the leadership number is still the master's own, but the
// store is not the one it led. The master faults at its next write or its next check of the leadership, and
// commits nothing on that store after.
public sealed class LostCommitTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_master_whose_store_lost_a_commit_it_saw_confirmed_faults_at_its_next_write_or_check_and_commits_nothing_after(
        bool writing)
    {
        var store = writing ? "lost_commit_write" : "lost_commit_idle";
        await using var standby = new Standby(database.ConnectionString, store);
        await using (var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = database.Provider(store),
            Schema = DurableSchema.Compile(),
            LeadershipCheckInterval = writing ? TimeSpan.FromDays(1) : TimeSpan.FromMilliseconds(200),
            CheckpointAge = TimeSpan.FromDays(1),
        }))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            await standby.KeepAsync();
            await items.InsertAsync(Item(items, 2, 2));
            await standby.FailOverAsync();

            if (writing)
            {
                var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 3, 3)).AsTask());
                Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            }

            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The master did not fault.");

            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => items.Get(Key(1))).Error);
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1 }, await StoredAsync(database.ConnectionString, store));
    }

    // The lost commit holds only a refusal: the receipt of a duplicate insert and the admission state, with the
    // sequence and the last root ID as they were. Without the check the refusal disappears and a repeat of its
    // ID could execute.
    [PostgreSqlFact]
    public async Task A_master_whose_store_lost_a_commit_of_only_its_admission_state_faults_at_its_next_check()
    {
        const string store = "lost_state_commit";
        await using var standby = new Standby(database.ConnectionString, store);
        await using (var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = database.Provider(store),
            Schema = DurableSchema.Compile(),
            LeadershipCheckInterval = TimeSpan.FromMilliseconds(200),
            CheckpointAge = TimeSpan.FromDays(1),
        }))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            await standby.KeepAsync();

            var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 1, 2)).AsTask());
            Assert.Equal(LatticeErrorEnum.DuplicateKey, refused.Error);
            var id = Assert.NotNull(refused.OperationId).ToString();
            Assert.Equal(1L, await ReceiptsAsync(store, id));
            await standby.FailOverAsync();
            Assert.Equal(0L, await ReceiptsAsync(store, id));

            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The master did not fault.");
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1 }, await StoredAsync(database.ConnectionString, store));
    }

    private async Task<long> ReceiptsAsync(string store, string operationId)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM {store}.receipts WHERE operation_id = '{operationId}'", connection);

        return (long)(await count.ExecuteScalarAsync())!;
    }
}
