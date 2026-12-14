using System.Buffers;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

// The saved base in PostgreSQL: a row per entity type and key that updates in place, and saves and
// moves that a superseded master cannot make (docs/design/checkpoint-and-load.md).
public sealed class BaseTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact(Skip = SavedBase.NotBuilt)]
    public async Task The_base_is_keyed_by_type_and_key_finds_rows_by_root_id_and_leaves_room_for_updates_in_place()
    {
        var provider = database.Provider("base_layout");
        var session = await provider.OpenAsync(new byte[] { 1 }, default);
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

    [PostgreSqlFact(Skip = SavedBase.NotBuilt)]
    public async Task A_superseded_master_can_neither_save_the_base_nor_move_its_position()
    {
        var provider = database.Provider("base_fence");
        var saved = new LatticeSavedRoot(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>(new byte[] { 10 }));
        var newer = saved with { RootId = 2, Image = new ReadOnlySequence<byte>(new byte[] { 20 }) };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, token);
            await session.SaveBaseAsync(default, new[] { saved }, token);
            await ExecuteAsync("UPDATE base_fence.leadership SET number = number + 1", token);
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.SaveBaseAsync(new long[] { 1 }, new[] { newer }, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await ExecuteAsync("UPDATE base_fence.leadership SET number = number + 1", token);
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.MoveBaseAsync(1, new byte[] { 1 }, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        });

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0UL, session.HeadAtOpen.BaseSequence);
            Assert.True(session.HeadAtOpen.BaseState.IsEmpty);
            Assert.Equal([10], Assert.Single(await ProviderBase.ReadAsync(session, token)));
        });
    }

    [PostgreSqlFact(Skip = SavedBase.NotBuilt)]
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
            var commit = session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, token)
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
            await session.SaveBaseAsync(default, new[] { root }, token);
            Assert.False(commit.IsCompleted);

            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(403926)", observer);
            await release.ExecuteNonQueryAsync(token);
            Assert.Equal(1UL, await commit);
            await session.MoveBaseAsync(1, new byte[] { 1 }, token);
        }, create: true);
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
