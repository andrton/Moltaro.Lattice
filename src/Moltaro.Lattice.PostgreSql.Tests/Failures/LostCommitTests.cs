using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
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
        await using (var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            PersistenceProvider = database.Provider(store),
            Schema = DurableSchema.Compile(),
            LeadershipCheckInterval = writing ? TimeSpan.FromDays(1) : TimeSpan.FromMilliseconds(200),
            CheckpointAge = TimeSpan.FromDays(1),
        }))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            await items.InsertAsync(Item(items, 2, 2));
            await LoseLastCommitAsync(store);

            if (writing)
            {
                var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 3, 3)).AsTask());
                Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            }

            using var limit = new CancellationTokenSource(TestWait.Bound);
            while (master.State != LatticeDatabaseStateEnum.Faulted)
            {
                await Task.Delay(10, limit.Token);
            }

            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => items.Get(Key(1))).Error);
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1 }, await StoredAsync(database.ConnectionString, store));
    }

    // The store as a standby holds it that did not receive the last commit: without its journal entry and
    // receipt, and with the counters before it. The last commit inserted one entity, which took one root ID.
    private async Task LoseLastCommitAsync(string store)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var lose = new NpgsqlCommand($"""
            BEGIN;
            DELETE FROM {store}.journal WHERE sequence = (SELECT sequence FROM {store}.control);
            DELETE FROM {store}.receipts WHERE sequence = (SELECT sequence FROM {store}.control);
            UPDATE {store}.control SET sequence = sequence - 1, last_root_id = last_root_id - 1;
            COMMIT
            """, connection);
        await lose.ExecuteNonQueryAsync();
    }
}
