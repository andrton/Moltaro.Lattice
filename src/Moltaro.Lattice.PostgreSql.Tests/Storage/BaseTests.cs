using System.Buffers;
using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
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
        await using var standby = new Standby(database.ConnectionString, store);
        var provider = database.Provider(store);
        var saved = new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new byte[] { 10 }));
        var newer = saved with { RootId = 2, Image = new ReadOnlySequence<byte>(new byte[] { 20 }) };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);
            await session.SaveBaseAsync(default, new[] { saved }, ProgressReports.Ignored, token);
            await standby.KeepAsync();
            var next = ProviderWrites.Admission(2);
            var decision = ofRefusals ? new LatticePersistenceDecision(next, new byte[] { 5 }, null) : ProviderWrites.Success(next);
            await session.CommitAsync(1, ofRefusals ? 1 : 2, new byte[] { 2 }, new[] { decision }, ProgressReports.Ignored, token);
            await standby.FailOverAsync();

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

    // The session never heard that the commit was made: the check of the leadership found it in the store.
    [PostgreSqlFact]
    public async Task A_save_is_refused_after_the_store_lost_a_commit_whose_unknown_outcome_the_check_of_the_leadership_had_settled()
    {
        const string store = "base_lost_settled";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var standby = new Standby(database.ConnectionString, store);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);
            await standby.KeepAsync();
            proxy.DropRepliesOfLast();
            using var attempt = new CancellationTokenSource();
            var commit = session.CommitAsync(1, 2, new byte[] { 2 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(2)) }, ProgressReports.Ignored, attempt.Token).AsTask();
            await Eventually.HoldsAsync(async _ => (await standby.ReadAsync()).Commits > standby.Kept.Commits, "The commit was not made.");
            await attempt.CancelAsync();
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, (await Assert.ThrowsAsync<LatticeException>(() => commit)).Error);
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            await standby.FailOverAsync();

            var root = new LatticeSavedRoot(1, new byte[] { 1 }, 2, new ReadOnlySequence<byte>(new byte[] { 20 }));
            var refused = await Assert.ThrowsAsync<LatticeException>(() =>
                session.SaveBaseAsync(default, new[] { root }, ProgressReports.Ignored, token).AsTask());

            Assert.Equal(LatticeErrorEnum.LeadershipLost, refused.Error);
        }, create: true);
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

    // A save under way holds the count of the transactions of the base, which the check of the leadership reads.
    [PostgreSqlFact]
    public async Task A_commit_and_a_check_of_the_leadership_do_not_wait_for_a_save_of_the_base_in_progress()
    {
        await ProviderWrites.InSessionAsync(database.Provider("base_held"), async (session, token) =>
        {
            await using var saving = await ConnectAsync();
            await using var hold = new NpgsqlCommand("""
                BEGIN;
                SELECT FROM base_held.leadership FOR SHARE;
                UPDATE base_held.base_position SET generation = generation + 1
                """, saving);
            await hold.ExecuteNonQueryAsync(token);

            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);

            Assert.True(await session.ConfirmLeadershipAsync(token));
        }, create: true);
    }

    // The reply of a save is lost while the save still runs on the server, held at its COMMIT. The next call opens another
    // connection, before the save ends or after it, and removes the row that the save stored. One that comes to the server
    // only after that connection is LateBaseSaveProbes.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_given_up_while_it_runs_on_the_server_takes_effect_before_the_next_call_whether_it_ends_first_or_not(bool endsFirst)
    {
        var store = endsFirst ? "base_ended" : "base_running";
        var gate = endsFirst ? 403927 : 403928;
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            await session.CommitAsync(0, 2, new byte[] { 1 },
                new[] { ProviderWrites.Success(ProviderWrites.Admission(1)), ProviderWrites.Success(ProviderWrites.Admission(2)) }, ProgressReports.Ignored, token);
            var kept = new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new byte[] { 10 }));
            var deleted = new LatticeSavedRoot(1, new byte[] { 2 }, 2, new ReadOnlySequence<byte>(new byte[] { 20 }));
            await session.SaveBaseAsync(default, new[] { kept }, ProgressReports.Ignored, token);
            await using var observer = await ConnectAsync();
            await using var hold = new NpgsqlCommand($"""
                CREATE FUNCTION {store}.pause() RETURNS trigger LANGUAGE plpgsql SET lock_timeout = 0 AS $$
                BEGIN
                    PERFORM pg_advisory_xact_lock({gate});
                    RETURN NEW;
                END $$;
                CREATE CONSTRAINT TRIGGER hold_save AFTER INSERT ON {store}.base
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {store}.pause();
                SELECT pg_advisory_lock({gate})
                """, observer);
            await hold.ExecuteNonQueryAsync(token);

            using var attempt = new CancellationTokenSource();
            var given = session.SaveBaseAsync(default, new[] { deleted }, ProgressReports.Ignored, attempt.Token).AsTask();
            await using var held = new NpgsqlCommand(
                $"SELECT EXISTS (SELECT FROM pg_locks WHERE locktype = 'advisory' AND objid = {gate} AND NOT granted)", observer);
            await Eventually.HoldsAsync(async limit => await held.ExecuteScalarAsync(limit) is true, "The save did not come to its COMMIT.");

            // The cancel request of the client does not reach the server.
            proxy.Refuse();
            await attempt.CancelAsync();
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, (await Assert.ThrowsAsync<LatticeException>(() => given)).Error);
            proxy.Restore();

            // Lets the save go once another connection waits for it, on the server, since that one waits a second at most.
            var others = endsFirst ? "false" : "NOT EXISTS (SELECT FROM pg_locks WHERE NOT granted AND locktype <> 'advisory')";
            await using var release = new NpgsqlCommand($"""
                DO $$ BEGIN
                    WHILE {others} LOOP
                        PERFORM pg_sleep(0.01);
                    END LOOP;
                    PERFORM pg_advisory_unlock({gate});
                END $$
                """, observer);
            using var releasing = CancellationTokenSource.CreateLinkedTokenSource(token);
            var released = release.ExecuteNonQueryAsync(releasing.Token);
            try
            {
                if (endsFirst)
                {
                    await released;
                    await using var saved = new NpgsqlCommand($"SELECT count(*) = 2 FROM {store}.base", observer);
                    await Eventually.HoldsAsync(async limit => await saved.ExecuteScalarAsync(limit) is true, "The save did not end.");
                }

                await session.SaveBaseAsync(new long[] { 2 }, default, ProgressReports.Ignored, token);
                await released;
            }
            finally
            {
                // A save that failed before it waited leaves the loop on the server without an end, and the close of the
                // observer would wait for it.
                await releasing.CancelAsync();
                await Record.ExceptionAsync(() => released);
            }

            await session.MoveBaseAsync(2, new byte[] { 1 }, token);

            Assert.True(await session.ConfirmLeadershipAsync(token));
            Assert.Equal([10], Assert.Single(await ProviderBase.ReadAsync(session, token)));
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
        await SystemPort.AskAsync(() => connection.OpenAsync());
        return connection;
    }
}
