using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Probes of a commit whose outcome the master cannot know, against docs/decisions/write-acknowledgment.md and
// docs/design/milestone-1-engine-contract.md, "How a failure of the store ends": a write is never lost, never
// applied twice and never acknowledged before it committed, also when the server commits it after the master
// gave up on it, and an error PostgreSQL raises at COMMIT is a definite rollback.
public sealed class LateCommitProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The advisory lock a deferred trigger on the receipts waits for, held by the probe.
    private const long Gate = 7_301_029;

    [PostgreSqlFact]
    public async Task A_commit_the_server_receives_after_the_master_gave_up_on_it_is_published_once_and_never_sent_again()
    {
        var ids = new List<LatticeOperationId>();
        await using var proxy = new StallingProxy(database.ConnectionString);
        await using (var master = await LatticeDatabase.OpenAsync(Settings(proxy.ConnectionString, "late_commit", ids, TimeSpan.FromSeconds(1))))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));

            // The group and its COMMIT are held in the network until the attempt has given up on them.
            proxy.Stall();
            var write = items.InsertAsync(Item(items, 2, 2)).AsTask();
            await HoldsAsync(() => proxy.Abandoned > 0 && proxy.HeldBytes > 0);
            Assert.False(write.IsCompleted);

            await proxy.ReleaseAsync();
            proxy.Restore();
            var written = await write.WaitAsync(TestWait.Bound);
            Assert.Equal(ids[1], written.OperationId);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            await items.InsertAsync(Item(items, 3, 3));
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 3 }, await StoredAsync(database.ConnectionString, "late_commit"));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM late_commit.journal WHERE operation_id = $1", ids[1]));
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_held_at_its_commit_while_the_connection_is_cut_runs_exactly_once(bool terminated)
    {
        var store = terminated ? "held_terminated" : "held_completed";
        var ids = new List<LatticeOperationId>();
        await using var proxy = new OutageProxy(database.ConnectionString);
        await using var gate = await ConnectAsync();
        await using (var master = await LatticeDatabase.OpenAsync(Settings(proxy.ConnectionString, store, ids, TestWait.Bound)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            await ExecuteAsync(gate, $"""
                CREATE FUNCTION {store}.wait_at_commit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM pg_advisory_xact_lock_shared({Gate});
                    RETURN NEW;
                END $$;
                CREATE CONSTRAINT TRIGGER wait_at_commit AFTER INSERT ON {store}.receipts
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {store}.wait_at_commit();
                SELECT pg_advisory_lock({Gate})
                """);

            var write = items.InsertAsync(Item(items, 2, 2)).AsTask();
            await WaitingAtCommitAsync(gate);
            proxy.Cut();
            proxy.Restore();
            if (terminated)
            {
                Assert.True(await database.EndLeadershipAsync(store));
            }

            await ExecuteAsync(gate, $"SELECT pg_advisory_unlock({Gate})");
            var written = await write.WaitAsync(TestWait.Bound);
            Assert.Equal(ids[1], written.OperationId);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            await items.InsertAsync(Item(items, 3, 3));
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 3 }, await StoredAsync(database.ConnectionString, store));
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM {store}.journal WHERE operation_id = $1", ids[1]));
    }

    [PostgreSqlFact]
    public async Task An_error_postgresql_raises_at_commit_is_a_definite_rollback_that_leaves_the_master_ready()
    {
        var ids = new List<LatticeOperationId>();
        await using var admin = await ConnectAsync();
        await using (var master = await LatticeDatabase.OpenAsync(Settings(database.ConnectionString, "refused_at_commit", ids, TestWait.Bound)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            await ExecuteAsync(admin, """
                CREATE FUNCTION refused_at_commit.refuse() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'refused at commit by the probe';
                END $$;
                CREATE CONSTRAINT TRIGGER refuse AFTER INSERT ON refused_at_commit.receipts
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION refused_at_commit.refuse()
                """);

            var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 2, 2)).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.Null(items.Get(Key(2)));

            await ExecuteAsync(admin, "DROP TRIGGER refuse ON refused_at_commit.receipts");
            await items.InsertAsync(Item(items, 3, 3));
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [3] = 3 }, await StoredAsync(database.ConnectionString, "refused_at_commit"));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM refused_at_commit.receipts WHERE operation_id = $1", ids[1]));
    }

    // The attempt timeout is how the master gives up on a commit. A probe that ends the commit otherwise gives it the bound
    // of a test wait: a shorter one, under load, has the driver cancel the commit on the server before the probe acts.
    private static LatticeDatabaseOptions Settings(string connectionString, string store, List<LatticeOperationId> ids, TimeSpan attempt) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = new LatticePostgreSqlProvider(connectionString, store),
        Schema = DurableSchema.Compile(),
        PersistenceAttemptTimeout = attempt,
        LeadershipCheckInterval = TimeSpan.FromDays(1),
        CheckpointAge = TimeSpan.FromDays(1),
        OperationSubmitting = ids.Add,
    };

    // Until the group of the master waits at its COMMIT for the advisory lock the probe holds. pg_locks shows every
    // database of the server: only a waiter that the gate's own session blocks is this probe's.
    private static async Task WaitingAtCommitAsync(NpgsqlConnection gate)
    {
        await using var waiting = new NpgsqlCommand($"""
            SELECT EXISTS(SELECT FROM pg_locks WHERE locktype = 'advisory' AND objid = {Gate} AND NOT granted
                AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))
            """, gate);
        using var limit = new CancellationTokenSource(TestWait.Bound);
        while (await waiting.ExecuteScalarAsync(limit.Token) is not true)
        {
            await Task.Delay(10, limit.Token);
        }
    }

    private static async Task HoldsAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        while (!condition())
        {
            await Task.Delay(10, limit.Token);
        }
    }

    private async Task<long> CountAsync(string sql, LatticeOperationId id)
    {
        await using var connection = await ConnectAsync();
        await using var count = new NpgsqlCommand(sql, connection);
        count.Parameters.AddWithValue(id.ToString());
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<NpgsqlConnection> ConnectAsync()
    {
        var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
