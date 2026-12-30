using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Probes against "a failed open leaves the store as it was, its leaderships included, and the next open
// works" (ILatticePersistenceProvider.OpenAsync), at the last moment an open can fail: its COMMIT has reached the server and
// a deferred trigger holds it there. The open has then advanced the number and put its leadership in the place of the one
// before it, which wrote nothing yet.
public sealed class FailedOpenProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const int Gate = 340202;

    // The connect timeout of an open through a silent network, twice which the cancel request of Npgsql waits.
    private const int ConnectSeconds = 3;

    // The running master lost its session and wrote nothing yet, so the open takes the place of its leadership in the line.
    // The open is ended before its commit; the running master takes the store back, writes, and its position belongs to
    // every later master.
    [PostgreSqlTheory]
    [InlineData("open_killed", true)]
    [InlineData("open_cancelled", false)]
    public async Task An_open_ended_in_its_commit_leaves_the_line_and_the_master_whose_place_it_took_goes_on(string store, bool killed)
    {
        LatticePosition before;
        await using (var first = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store)))
        {
            before = await InsertAsync(first, 1);
        }

        LatticePosition after;
        await using (var running = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store)))
        {
            Assert.Equal(before, running.Position);
            var stored = await StoredLeadershipsAsync(store);
            Assert.True(await database.EndLeadershipAsync(store));

            await using var gate = await HoldCommitsOfOpensAsync(store);
            using var cancellation = new CancellationTokenSource();
            var opening = LatticeDatabase.OpenAsync(Options(database.ConnectionString, store), cancellation.Token).AsTask();
            await HeldAsync(gate, opening);
            if (killed)
            {
                Assert.True(await database.EndLeadershipAsync(store));
                Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(TestWait.Bound))).Error);
            }
            else
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(TestWait.Bound));
            }

            await Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync(store), "The failed open still holds the store.");
            Assert.Equal(stored, await StoredLeadershipsAsync(store));

            after = await InsertAsync(running, 2);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, running.State);
        }

        await RemoveGateAsync(store);
        for (var later = 0; later < 2; later++)
        {
            await using var next = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store));
            Assert.Equal(after, next.Position);
            await next.WaitForPositionAsync(before, TimeSpan.FromMilliseconds(1));
            await next.WaitForPositionAsync(after, TimeSpan.FromMilliseconds(1));
        }
    }

    // The commit of the open lands and its reply does not: the store is led by nobody, under a number nobody has. The
    // earlier master may not come back, and the next open takes the place of that leadership.
    [PostgreSqlFact]
    public async Task An_open_whose_commit_landed_and_whose_reply_was_lost_leaves_a_store_that_opens_and_keeps_its_positions()
    {
        const string store = "open_unheard";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var running = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store));
        var before = await InsertAsync(running, 1);
        var number = await database.LeadershipNumberAsync(store);
        Assert.True(await database.EndLeadershipAsync(store));

        await using (var gate = await HoldCommitsOfOpensAsync(store))
        {
            using var cancellation = new CancellationTokenSource();
            var silent = new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { Timeout = ConnectSeconds }.ConnectionString;
            var opening = LatticeDatabase.OpenAsync(Options(silent, store), cancellation.Token).AsTask();
            await HeldAsync(gate, opening);
            proxy.DropReplies();
            await using (var release = new NpgsqlCommand($"SELECT pg_advisory_unlock({Gate})", gate))
            {
                await release.ExecuteNonQueryAsync();
            }

            await Eventually.HoldsAsync(async _ => await database.LeadershipNumberAsync(store) != number, "The commit of the open did not land.");
            Assert.False(opening.IsCompleted, "The open heard of its commit.");
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(TestWait.Bound));
        }

        await RemoveGateAsync(store);
        await Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync(store), "The failed open still holds the store.");
        await Assert.ThrowsAsync<LatticeException>(() => InsertAsync(running, 2));

        await using var next = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store));
        Assert.Equal((number >> 32) + 2, await database.LeadershipNumberAsync(store) >> 32);
        Assert.Equal(before, next.Position);
        var later = await InsertAsync(next, 3);
        await next.WaitForPositionAsync(before, TimeSpan.FromMilliseconds(1));
        Assert.NotEqual(before, later);
        Assert.Equal(2, (await StoredLeadershipsAsync(store)).Split('|').Length - 1);
    }

    // The number has no place left in the order: the open is refused, and changes nothing however often it is tried.
    [PostgreSqlFact]
    public async Task An_open_of_a_store_whose_numbers_are_used_up_is_refused_and_changes_nothing()
    {
        const string store = "numbers_used_up";
        LatticePosition written;
        await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store)))
        {
            written = await InsertAsync(master, 1);
        }

        await ExecuteAsync($"UPDATE {store}.leadership SET number = ({int.MaxValue - 1}::bigint << 32) | 7");
        await using (var last = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store)))
        {
            await last.WaitForPositionAsync(written, TimeSpan.FromMilliseconds(1));
        }

        var stored = await StoredLeadershipsAsync(store);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(Options(database.ConnectionString, store)).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            await Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync(store), "The refused open still holds the store.");
            Assert.Equal(stored, await StoredLeadershipsAsync(store));
        }
    }

    private static async Task<LatticePosition> InsertAsync(ILatticeDatabase master, int product)
    {
        var items = master.Set("Item");
        return (await items.InsertAsync(Item(items, product, product)).AsTask().WaitAsync(TestWait.Bound)).Position;
    }

    // From now on the COMMIT of an open waits in the server for the lock that the connection returned holds.
    private async Task<NpgsqlConnection> HoldCommitsOfOpensAsync(string store)
    {
        var gate = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => gate.OpenAsync());
        await using var hold = new NpgsqlCommand($"""
            CREATE FUNCTION {store}.pause() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock({Gate});
                RETURN NEW;
            END $$;
            CREATE CONSTRAINT TRIGGER hold_open AFTER INSERT OR UPDATE ON {store}.leaderships
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {store}.pause();
            SELECT pg_advisory_lock({Gate})
            """, gate);
        await hold.ExecuteNonQueryAsync();
        return gate;
    }

    private Task RemoveGateAsync(string store) => ExecuteAsync($"DROP TRIGGER hold_open ON {store}.leaderships; DROP FUNCTION {store}.pause()");

    private static Task HeldAsync(NpgsqlConnection gate, Task opening) =>
        Eventually.HoldsAsync(async token =>
        {
            Assert.False(opening.IsCompleted, "The open ended before its commit.");
            await using var blocked = new NpgsqlCommand(
                $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE {gate.ProcessID} = ANY (pg_blocking_pids(pid)) AND query = 'COMMIT')", gate);
            return await blocked.ExecuteScalarAsync(token) is true;
        }, "The commit of the open did not reach the store.");

    // The number, the line and the counters of the store as text, one entry of the line after each bar.
    private async Task<string> StoredLeadershipsAsync(string store)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand($"""
            SELECT (SELECT number FROM {store}.leadership) || ' ' || (SELECT control::text FROM {store}.control) || ' ' ||
                (SELECT string_agg('|' || start_sequence || ':' || number, '' ORDER BY start_sequence) FROM {store}.leaderships)
            """, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
