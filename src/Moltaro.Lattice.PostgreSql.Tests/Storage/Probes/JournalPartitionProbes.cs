using System.Buffers;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage.Probes;

// Probes of the partitions of the journal against what the database guarantees: a lock another session
// holds delays a write but does not refuse it or fault the master (AGENTS.md, principle 9), and a master
// that opens reads a base position and a journal after it that form one committed prefix, whatever a
// predecessor's last move removes meanwhile (docs/decisions/checkpoint-and-journal.md).
public sealed class JournalPartitionProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const decimal Span = 1 << 18;

    [PostgreSqlFact]
    public async Task A_lock_another_session_holds_on_the_journal_delays_a_write_that_needs_a_new_partition_and_does_not_fault_the_master()
    {
        var provider = database.Provider("held_master");
        await using (await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = provider, Schema = DurableSchema.Compile() }))
        {
        }

        // The journal is empty; without its first partition, as a move leaves it once the position passed
        // it, the next commit has to create the partition it needs.
        await ExecuteAsync("ALTER TABLE held_master.journal DETACH PARTITION held_master.journal_0; DROP TABLE held_master.journal_0");

        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = provider });
        await using var holder = await ConnectAsync();

        // The lock ANALYZE, VACUUM or CREATE INDEX CONCURRENTLY takes; inserts into the journal pass it.
        await using (var hold = new NpgsqlCommand("BEGIN; LOCK TABLE held_master.journal IN SHARE UPDATE EXCLUSIVE MODE", holder))
        {
            await hold.ExecuteNonQueryAsync();
        }

        var write = master.Set("Item").InsertAsync(Item(master, 1)).AsTask();

        // Held until the write has waited for the lock and stopped waiting, or ended.
        var waited = false;
        while (!write.IsCompleted)
        {
            var waiting = await WaitsForJournalAsync("held_master");
            if (waited && !waiting)
            {
                break;
            }

            waited |= waiting;
        }

        await using (var release = new NpgsqlCommand("ROLLBACK", holder))
        {
            await release.ExecuteNonQueryAsync();
        }

        var outcome = await Record.ExceptionAsync(() => write.WaitAsync(TestWait.Bound));
        Assert.True(outcome is null, $"The write failed and the master is {master.State}: {outcome?.Message} {outcome?.InnerException?.InnerException?.Message}");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [PostgreSqlFact]
    public async Task A_store_opened_while_the_last_move_of_its_predecessor_commits_gives_a_journal_without_a_gap_after_its_position()
    {
        var provider = database.Provider("overlap");
        var admissions = Enumerable.Range(1, 7).Select(value => ProviderWrites.Admission((byte)value)).ToArray();
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 3, new byte[] { 1 }, Successes(admissions[..3]), ProgressReports.Ignored, token), create: true);
        await ExecuteAsync($"UPDATE overlap.control SET sequence = {Span - 3}");

        // A move of the position waits inside its transaction while the observer holds this lock. The wait is free of
        // the lock timeout of the connection for the base, which would end the move after a second; only the observer
        // ends it.
        await ExecuteAsync("""
            CREATE FUNCTION overlap.pause() RETURNS trigger LANGUAGE plpgsql SET lock_timeout = 0 AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(735012);
                RETURN NEW;
            END $$;
            CREATE TRIGGER pause_move BEFORE UPDATE ON overlap.base_position FOR EACH ROW EXECUTE FUNCTION overlap.pause();
            """);

        var token = TestContext.Current.CancellationToken;
        var predecessor = await provider.OpenAsync(null, AnyCatalog.Accepted, 0, token);
        Assert.Equal((ulong)Span + 1, await predecessor.CommitAsync((ulong)(Span - 3), 7, new byte[] { 2 }, Successes(admissions[3..]), ProgressReports.Ignored, token));
        await predecessor.SaveBaseAsync(default, new[] { new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new byte[] { 10 })) }, ProgressReports.Ignored, token);

        await using var observer = await ConnectAsync();
        await QueryAsync(observer, "SELECT pg_advisory_lock(735012)");

        // The predecessor loses the connection that holds the store; its connection for the base stays.
        await QueryAsync(observer, $"""
            SELECT pg_terminate_backend(pid) FROM pg_locks
            WHERE locktype = 'advisory' AND objsubid = 2 AND classid = {PostgreSqlDatabase.StoreLockKey} AND granted
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
            """);

        var move = predecessor.MoveBaseAsync((ulong)Span - 1, new byte[] { 9 }, token).AsTask();
        // pg_locks and pg_stat_activity show every database of the server: only waiters of this database count.
        while (await QueryAsync(observer, """
            SELECT EXISTS(SELECT FROM pg_locks WHERE locktype = 'advisory' AND objid = 735012 AND NOT granted
                AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))
            """) is not true)
        {
            Assert.False(move.IsCompleted);
        }

        var opening = provider.OpenAsync(null, AnyCatalog.Accepted, 0, token).AsTask();
        while (await QueryAsync(observer, """
            SELECT EXISTS(SELECT FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%advanced AS%')
            """) is not true)
        {
            Assert.False(opening.IsCompleted);
        }

        await QueryAsync(observer, "SELECT pg_advisory_unlock(735012)");
        await move.WaitAsync(TestWait.Bound, token);
        var successor = await opening.WaitAsync(TestWait.Bound, token);
        try
        {
            var head = successor.HeadAtOpen;
            var read = await Record.ExceptionAsync(async () =>
            {
                var next = head.BaseSequence;
                await foreach (var entry in successor.ReadJournalAsync(head.BaseSequence, head.Sequence, token))
                {
                    Assert.Equal(++next, entry.Sequence);
                }

                Assert.Equal(head.Sequence, next);
            });
            Assert.True(read is null,
                $"Position at open {head.BaseSequence} (the predecessor moved it to {Span - 1}), head {head.Sequence}: {read?.Message}");
        }
        finally
        {
            await successor.CloseAsync(token);
        }
    }

    private static LatticePersistenceDecision[] Successes(LatticePersistenceAdmission[] admissions) =>
        [.. admissions.Select(ProviderWrites.Success)];

    private static LatticeRecord Item(ILatticeDatabase master, int quantity) => new(master.Set("Item").EntityType)
    {
        ["Warehouse"] = 1,
        ["Product"] = 2,
        ["Quantity"] = quantity,
    };

    private async Task<bool> WaitsForJournalAsync(string schema)
    {
        await using var connection = await ConnectAsync();
        return await QueryAsync(connection, $"""
            SELECT EXISTS(SELECT FROM pg_locks WHERE NOT granted AND relation = '{schema}.journal'::regclass)
            """) is true;
    }

    private static async Task<object?> QueryAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await ConnectAsync();
        await QueryAsync(connection, sql);
    }

    private async Task<NpgsqlConnection> ConnectAsync()
    {
        var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        return connection;
    }
}
