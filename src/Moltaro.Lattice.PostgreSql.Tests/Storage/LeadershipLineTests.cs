using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.TestSupport.Persistence.ProviderLeaderships;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

// The leaderships that a store keeps, and the line that an open reads from them. What every provider owes is in the shared
// suite (ProviderLeaderships); here is what only the tables and the locks of PostgreSQL can show.
public sealed class LeadershipLineTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // With the open of the test, that many leaderships wrote or are about to: the rows of those between the first and the
    // last are written here, each with one commit.
    [PostgreSqlTheory]
    [InlineData(1_000, 0)]
    [InlineData(1_001, 1)]
    public async Task The_store_keeps_the_last_1000_leaderships(int leaderships, int firstStart)
    {
        var name = $"line_of_{leaderships}";
        var provider = database.Provider(name);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal([Entry(1, 0, start: 0)], session.HeadAtOpen.Leaderships.ToArray());
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);
        }, create: true);

        await ExecuteAsync($"""
            INSERT INTO {name}.leaderships (start_sequence, number)
                SELECT start, (start + 1) << 32 FROM generate_series(1::bigint, {leaderships - 2}) start;
            UPDATE {name}.leadership SET number = {leaderships - 1}::bigint << 32;
            UPDATE {name}.control SET sequence = {leaderships - 1};
            """);

        await ProviderWrites.InSessionAsync(provider, (session, _) =>
        {
            var expected = Enumerable.Range(firstStart, 1_000).Select(start => Entry(start + 1, start == leaderships - 1 ? 9u : 0u, (ulong)start));
            Assert.Equal(expected, session.HeadAtOpen.Leaderships.ToArray());
            return Task.CompletedTask;
        }, nonce: 9);

        Assert.Equal(1_000L, await ScalarAsync($"SELECT count(*) FROM {name}.leaderships"));
    }

    // The lock of the store left its session while the commit of the earlier master was under way, as a pooler or an
    // administrator can take it. The next open then goes as far as the advance, which waits for that commit. What it reads
    // after the wait has to count it.
    [PostgreSqlFact]
    public async Task A_leadership_ends_after_the_last_commit_of_its_master_also_when_that_commits_while_the_next_master_opens()
    {
        const string name = "late_commit";
        var token = TestContext.Current.CancellationToken;
        var provider = database.Provider(name);
        var earlier = await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0x8005_0005, token);
        Assert.Equal(1ul, await CommitAsync(earlier, 0, token));

        // The deferred trigger runs once COMMIT has arrived, and waits inside the transaction for the lock that the
        // observer holds.
        await using var observer = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => observer.OpenAsync(token));
        await using (var hold = new NpgsqlCommand($"""
            CREATE FUNCTION {name}.pause() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_unlock_all();
                PERFORM pg_advisory_xact_lock(340201);
                RETURN NEW;
            END $$;
            CREATE CONSTRAINT TRIGGER hold_commit AFTER INSERT ON {name}.receipts
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {name}.pause();
            SELECT pg_advisory_lock(340201)
            """, observer))
        {
            await hold.ExecuteNonQueryAsync(token);
        }

        var backend = (await database.LeadershipBackendAsync(name)).Pid;
        var late = CommitAsync(earlier, 1, token);
        await BlockedByAsync(observer, observer.ProcessID, late, "The commit did not reach the store.");
        var opening = provider.OpenAsync(null, AnyCatalog.Accepted, 6, token).AsTask();
        await BlockedByAsync(observer, backend, opening, "The open did not wait for the commit of the earlier master.");
        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(340201)", observer))
        {
            await release.ExecuteNonQueryAsync(token);
        }

        Assert.Equal(2ul, await late.WaitAsync(TestWait.Bound, token));
        var next = await opening.WaitAsync(TestWait.Bound, token);
        try
        {
            Assert.Equal(2ul, next.HeadAtOpen.Sequence);
            Assert.Equal([Entry(1, 0x8005_0005, start: 0), Entry(2, 6, start: 2)], next.HeadAtOpen.Leaderships.ToArray());
        }
        finally
        {
            await next.CloseAsync(token);
            await earlier.CloseAsync(token);
        }
    }

    private static Task<ulong> CommitAsync(ILatticePersistenceSession session, ulong sequence, CancellationToken cancellationToken)
    {
        var group = new[] { ProviderWrites.Success(ProviderWrites.Admission((byte)(sequence + 1))) };
        return session.CommitAsync(sequence, (long)sequence + 1, new byte[] { 1 }, group, ProgressReports.Ignored, cancellationToken).AsTask();
    }

    // Waits until a session of the server waits for a lock that the given one holds.
    private static Task BlockedByAsync(NpgsqlConnection observer, int pid, Task waiting, string failure) =>
        Eventually.HoldsAsync(async token =>
        {
            Assert.False(waiting.IsCompleted, failure);
            await using var blocked = new NpgsqlCommand("SELECT EXISTS (SELECT FROM pg_stat_activity WHERE $1 = ANY (pg_blocking_pids(pid)))", observer);
            blocked.Parameters.AddWithValue(pid);
            return await blocked.ExecuteScalarAsync(token) is true;
        }, failure);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
