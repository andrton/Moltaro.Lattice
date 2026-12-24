using System.Buffers;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

// The saved base in PostgreSQL: a row per entity type and key that updates in place, and saves and
// moves that a superseded master cannot make, each waiting for an earlier one still open on the server
// (docs/design/checkpoint-and-load.md).
public sealed class BaseTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task The_base_is_keyed_by_type_and_key_finds_rows_by_root_id_and_leaves_room_for_updates_in_place()
    {
        var provider = database.Provider("base_layout");
        var session = await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, default);
        await session.CloseAsync(default);
        await using var connection = await ConnectAsync();
        await using var indexes = new NpgsqlCommand("""
            SELECT i.indisprimary, i.indisunique, string_agg(a.attname, ',' ORDER BY k.ordinality)
            FROM pg_index i
            CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY k(attnum, ordinality)
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
            WHERE i.indrelid = 'base_layout.base'::regclass
            GROUP BY i.indexrelid, i.indisprimary, i.indisunique
            ORDER BY 3
            """, connection);
        var found = new List<(bool, bool, string)>();
        await using (var reader = await indexes.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                found.Add((reader.GetBoolean(0), reader.GetBoolean(1), reader.GetString(2)));
            }
        }

        Assert.Equal([(false, false, "root_id"), (true, true, "type_id,key")], found);

        await using var options = new NpgsqlCommand("""
            SELECT reloptions FROM pg_class WHERE oid = 'base_layout.base'::regclass
            """, connection);
        var settings = Assert.IsType<string[]>(await options.ExecuteScalarAsync());
        var fillfactor = Assert.Single(settings, setting => setting.StartsWith("fillfactor=", StringComparison.Ordinal));
        Assert.InRange(int.Parse(fillfactor["fillfactor=".Length..]), 10, 99);
        Assert.Contains(settings, setting => setting.StartsWith("autovacuum_", StringComparison.Ordinal));
    }

    [PostgreSqlFact]
    public async Task A_superseded_master_can_neither_save_the_base_nor_move_its_position()
    {
        var provider = database.Provider("base_fence");
        var saved = new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new byte[] { 10 }));
        var newer = saved with { RootId = 2, Image = new ReadOnlySequence<byte>(new byte[] { 20 }) };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);
            await session.SaveBaseAsync(default, new[] { saved }, ProgressReports.Ignored, token);
            await ExecuteAsync("UPDATE base_fence.leadership SET number = number + 1", token);
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.SaveBaseAsync(new long[] { 1 }, new[] { newer }, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.LeadershipLost, failure.Error);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await ExecuteAsync("UPDATE base_fence.leadership SET number = number + 1", token);
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.MoveBaseAsync(1, new byte[] { 1 }, token).AsTask());
            Assert.Equal(LatticeErrorEnum.LeadershipLost, failure.Error);
        });

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0UL, session.HeadAtOpen.BaseSequence);
            Assert.True(session.HeadAtOpen.BaseState.IsEmpty);
            Assert.Equal([10], Assert.Single(await ProviderBase.ReadAsync(session, token)));
        });
    }

    // After a failover of the store to a standby that had not received the last commit, the number is still the session's
    // own. A commit of refusals alone changes neither the sequence nor a root ID, only the count of commits.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_master_whose_store_lost_a_commit_can_neither_save_the_base_nor_move_its_position(bool ofRefusals)
    {
        var store = ofRefusals ? "base_lost_refusal" : "base_lost_write";
        var provider = database.Provider(store);
        var saved = new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new byte[] { 10 }));
        var newer = saved with { RootId = 2, Image = new ReadOnlySequence<byte>(new byte[] { 20 }) };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);
            await session.SaveBaseAsync(default, new[] { saved }, ProgressReports.Ignored, token);
            var next = ProviderWrites.Admission(2);
            if (ofRefusals)
            {
                var refusal = new LatticePersistenceDecision(next, new byte[] { 5 }, null);
                await session.CommitAsync(1, 1, new byte[] { 2 }, new[] { refusal }, ProgressReports.Ignored, token);
                await ExecuteAsync($"""
                    DELETE FROM {store}.receipts WHERE sequence IS NULL;
                    UPDATE {store}.control SET commits = commits - 1
                    """, token);
            }
            else
            {
                await session.CommitAsync(1, 2, new byte[] { 2 }, new[] { ProviderWrites.Success(next) }, ProgressReports.Ignored, token);
                await database.LoseLastCommitAsync(store);
            }

            foreach (var change in new Func<Task>[]
            {
                () => session.SaveBaseAsync(new long[] { 1 }, new[] { newer }, ProgressReports.Ignored, token).AsTask(),
                () => session.MoveBaseAsync(1, new byte[] { 1 }, token).AsTask(),
            })
            {
                Assert.Equal(LatticeErrorEnum.LeadershipLost, (await Assert.ThrowsAsync<LatticeException>(change)).Error);
            }
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0UL, session.HeadAtOpen.BaseSequence);
            Assert.True(session.HeadAtOpen.BaseState.IsEmpty);
            Assert.Equal([10], Assert.Single(await ProviderBase.ReadAsync(session, token)));
        });
    }

    // Commits run beside a save, so its transaction can find a commit in the store whose reply the session has not
    // received yet.
    [PostgreSqlFact]
    public async Task A_save_and_a_move_are_not_refused_when_the_store_holds_a_commit_more_than_the_session_saw_confirmed()
    {
        var provider = database.Provider("base_ahead");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);
            await ExecuteAsync("UPDATE base_ahead.control SET commits = commits + 1", token);

            var root = new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new byte[] { 10 }));
            await session.SaveBaseAsync(default, new[] { root }, ProgressReports.Ignored, token);
            await session.MoveBaseAsync(1, new byte[] { 1 }, token);

            Assert.Equal([10], Assert.Single(await ProviderBase.ReadAsync(session, token)));
        }, create: true);
    }

    [PostgreSqlFact]
    public async Task Saving_the_base_does_not_wait_for_a_journal_commit_in_progress()
    {
        var provider = database.Provider("base_beside");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            // A commit that holds its transaction open until the observer releases it.
            await using var observer = await ConnectAsync();
            await using var hold = new NpgsqlCommand("""
                CREATE FUNCTION base_beside.pause() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM pg_advisory_xact_lock(403926);
                    RETURN NEW;
                END $$;
                CREATE CONSTRAINT TRIGGER hold_commit AFTER INSERT OR UPDATE ON base_beside.receipts
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION base_beside.pause();
                SELECT pg_advisory_lock(403926)
                """, observer);
            await hold.ExecuteNonQueryAsync(token);
            var commit = session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token)
                .AsTask();
            await using var waiting = new NpgsqlCommand("""
                SELECT EXISTS(SELECT FROM pg_locks WHERE locktype = 'advisory'
                  AND objid = 403926 AND NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))
                """, observer);
            while (await waiting.ExecuteScalarAsync(token) is not true)
            {
                Assert.False(commit.IsCompleted);
            }

            var root = new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new byte[] { 10 }));
            await session.SaveBaseAsync(default, new[] { root }, ProgressReports.Ignored, token);
            Assert.False(commit.IsCompleted);

            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(403926)", observer);
            await release.ExecuteNonQueryAsync(token);
            Assert.Equal(1UL, await commit);
            await session.MoveBaseAsync(1, new byte[] { 1 }, token);
        }, create: true);
    }

    [PostgreSqlFact]
    public async Task A_save_waits_for_an_earlier_base_transaction_still_open_and_removes_the_row_it_inserted()
    {
        var provider = database.Provider("base_order");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.CommitAsync(0, 2, new byte[] { 1 },
                new[] { ProviderWrites.Success(ProviderWrites.Admission(1)), ProviderWrites.Success(ProviderWrites.Admission(2)) }, ProgressReports.Ignored, token);
            var kept = new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new byte[] { 10 }));
            await session.SaveBaseAsync(default, new[] { kept }, ProgressReports.Ignored, token);

            // An earlier save whose reply was lost is still open on the server, as a base transaction is:
            // it holds the base position and has inserted the row of root 2, which is deleted since.
            await using var earlier = await ConnectAsync();
            await using var open = new NpgsqlCommand("""
                BEGIN;
                SELECT FROM base_order.base_position FOR UPDATE;
                INSERT INTO base_order.base VALUES (1, '\x0002', 2, '\x14')
                """, earlier);
            await open.ExecuteNonQueryAsync(token);

            // The earlier save commits, on the server, as soon as the removal waits for it. The removal waits for a
            // lock at most a second, which round trips of the test can exceed under load.
            await using var commit = new NpgsqlCommand("""
                DO $$ BEGIN
                    WHILE NOT EXISTS (SELECT FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) LOOP
                        PERFORM pg_sleep(0.01);
                    END LOOP;
                END $$;
                COMMIT
                """, earlier);
            var committed = commit.ExecuteNonQueryAsync(token);
            var removal = session.SaveBaseAsync(new long[] { 2 }, default, ProgressReports.Ignored, token).AsTask();
            await Task.WhenAll(removal, committed);

            Assert.Equal([10], Assert.Single(await ProviderBase.ReadAsync(session, token)));
        }, create: true);
    }

    [PostgreSqlFact]
    public async Task A_master_that_takes_the_store_while_a_move_of_the_base_is_open_opens_at_the_position_that_move_commits()
    {
        var provider = database.Provider("base_takeover");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.CommitAsync(0, 2, new byte[] { 1 },
                new[] { ProviderWrites.Success(ProviderWrites.Admission(1)), ProviderWrites.Success(ProviderWrites.Admission(2)) }, ProgressReports.Ignored, token);
        }, create: true);

        // The move of a master whose own connection is gone, still open on its connection for the base.
        using var limit = new CancellationTokenSource(TestWait.Bound);
        await using var mover = await ConnectAsync();
        await using var move = new NpgsqlCommand("""
            BEGIN;
            SELECT FROM base_takeover.leadership FOR SHARE;
            SELECT FROM base_takeover.base_position FOR UPDATE;
            UPDATE base_takeover.base_position SET sequence = 2, state = '\x02'
            """, mover);
        await move.ExecuteNonQueryAsync(limit.Token);

        var opening = provider.OpenAsync(null, AnyCatalog.Accepted, 0, limit.Token).AsTask();
        await BlockedOrDoneAsync(opening, mover.ProcessID, limit.Token);
        await using var commit = new NpgsqlCommand("COMMIT", mover);
        await commit.ExecuteNonQueryAsync(limit.Token);
        var session = await opening;
        try
        {
            Assert.Equal(2UL, session.HeadAtOpen.BaseSequence);
            Assert.Equal([2], session.HeadAtOpen.BaseState.ToArray());
        }
        finally
        {
            await session.CloseAsync(limit.Token);
        }
    }

    // Until the call ends or waits for a lock the given backend holds.
    private async Task BlockedOrDoneAsync(Task call, int holder, CancellationToken token)
    {
        await using var observer = await ConnectAsync();
        await using var blocked = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE $1 = ANY(pg_blocking_pids(pid)))", observer);
        blocked.Parameters.AddWithValue(holder);
        while (!call.IsCompleted && await blocked.ExecuteScalarAsync(token) is not true)
        {
            token.ThrowIfCancellationRequested();
        }
    }

    private async Task ExecuteAsync(string sql, CancellationToken token)
    {
        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<NpgsqlConnection> ConnectAsync()
    {
        var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
