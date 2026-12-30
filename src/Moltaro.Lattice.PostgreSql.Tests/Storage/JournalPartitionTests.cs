using System.Globalization;
using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

// The journal is partitioned by ranges of sequences. A commit always finds the partition of its
// sequences; a move of the base position removes each partition wholly at or below the position
// without a lock that stalls commits, gives up within its lock timeout and finishes on a later
// move. Receipts keep their own retention (docs/design/checkpoint-and-load.md).
public sealed class JournalPartitionTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_move_removes_each_partition_wholly_at_or_below_the_position_and_keeps_the_journal_after_it_and_every_receipt()
    {
        var provider = database.Provider("partitions");
        var admissions = Enumerable.Range(1, 7).Select(value => ProviderWrites.Admission((byte)value)).ToArray();
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(3UL, await session.CommitAsync(0, 3, new byte[] { 1 }, Successes(admissions[..3]), ProgressReports.Ignored, token));
        }, create: true);

        var first = Assert.Single(await PartitionsAsync("partitions"));
        Assert.Equal(0m, first.Lower);
        var span = first.Upper;

        // Two sequences before the end of the first partition, a group then crosses into the next.
        await ExecuteAsync($"UPDATE partitions.control SET sequence = {span - 3}");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            var last = (ulong)(span + 1);
            Assert.Equal(last, await session.CommitAsync((ulong)(span - 3), 7, new byte[] { 2 }, Successes(admissions[3..]), ProgressReports.Ignored, token));
            Assert.Equal([(0m, span), (span, 2 * span)], await PartitionsAsync("partitions"));
            Assert.Equal(Enumerable.Range(-2, 4).Select(offset => (ulong)(span + offset)), await SequencesAsync(session, (ulong)(span - 3), last, token));

            // The first partition still holds the sequence just below the position.
            await session.MoveBaseAsync((ulong)(span - 2), new byte[] { 1 }, token);
            Assert.Equal([(0m, span), (span, 2 * span)], await PartitionsAsync("partitions"));

            await session.MoveBaseAsync((ulong)(span - 1), new byte[] { 2 }, token);
            Assert.Equal([(span, 2 * span)], await PartitionsAsync("partitions"));
            Assert.Equal([(ulong)span, last], await SequencesAsync(session, (ulong)(span - 1), last, token));
            foreach (var admission in admissions)
            {
                Assert.NotNull(await session.FindReceiptAsync(admission.OperationId, token));
            }
        });

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal((ulong)(span + 1), session.HeadAtOpen.Sequence);
            Assert.Equal((ulong)(span - 1), session.HeadAtOpen.BaseSequence);
            Assert.Equal([2], session.HeadAtOpen.BaseState.ToArray());
        });
    }

    [PostgreSqlFact]
    public async Task A_move_refused_after_the_store_lost_a_commit_removes_no_partition()
    {
        var provider = database.Provider("kept_partition");
        await using var standby = new Standby(database.ConnectionString, "kept_partition");
        // A store that has committed holds an admission state; only then may its sequence be moved ahead.
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token), create: true);
        var span = Assert.Single(await PartitionsAsync("kept_partition")).Upper;
        await ExecuteAsync($"UPDATE kept_partition.control SET sequence = {span}");

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await standby.KeepAsync();
            await session.CommitAsync((ulong)span, 1, new byte[] { 1 }, Successes([ProviderWrites.Admission(1)]), ProgressReports.Ignored, token);
            var before = await PartitionsAsync("kept_partition");
            Assert.Contains((0m, span), before);
            await standby.FailOverAsync();

            var refused = await Assert.ThrowsAsync<LatticeException>(() =>
                session.MoveBaseAsync((ulong)span, new byte[] { 1 }, token).AsTask());

            Assert.Equal(LatticeErrorEnum.LeadershipLost, refused.Error);
            Assert.Equal(before, await PartitionsAsync("kept_partition"));
        });
    }

    [PostgreSqlFact]
    public async Task A_lock_held_on_the_journal_makes_the_removal_give_up_and_a_later_move_finishes_it()
    {
        var provider = database.Provider("held_partition");
        // A store that has committed holds an admission state; only then may its sequence be moved ahead.
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token), create: true);
        var span = Assert.Single(await PartitionsAsync("held_partition")).Upper;
        await ExecuteAsync($"UPDATE held_partition.control SET sequence = {span}");

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal((ulong)span + 1, await session.CommitAsync(
                (ulong)span, 1, new byte[] { 1 }, Successes([ProviderWrites.Admission(1)]), ProgressReports.Ignored, token));
            await using (var holder = await ConnectAsync())
            {
                await using var hold = new NpgsqlCommand("BEGIN; LOCK TABLE held_partition.journal IN SHARE MODE", holder);
                await hold.ExecuteNonQueryAsync(token);

                // The position moves; the removal waits no longer than its lock timeout.
                await session.MoveBaseAsync((ulong)span, new byte[] { 1 }, token);
                Assert.Contains((0m, span), await PartitionsAsync("held_partition"));
            }

            await session.MoveBaseAsync((ulong)span, new byte[] { 2 }, token);
            Assert.Equal([(span, 2 * span)], await PartitionsAsync("held_partition"));
        });

        await ProviderWrites.InSessionAsync(provider, (session, _) =>
        {
            Assert.Equal((ulong)span, session.HeadAtOpen.BaseSequence);
            Assert.Equal([2], session.HeadAtOpen.BaseState.ToArray());
            return Task.CompletedTask;
        });
    }

    [PostgreSqlFact]
    public async Task The_last_partition_ends_at_the_last_unsigned_position()
    {
        var provider = database.Provider("last_partition");
        // A store that has committed holds an admission state; only then may its sequence be moved ahead.
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token), create: true);
        await ExecuteAsync("UPDATE last_partition.control SET sequence = 18446744073709551613");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            var group = Successes([ProviderWrites.Admission(1), ProviderWrites.Admission(2)]);
            Assert.Equal(ulong.MaxValue, await session.CommitAsync(ulong.MaxValue - 2, 2, new byte[] { 1 }, group, ProgressReports.Ignored, token));
            await session.MoveBaseAsync(ulong.MaxValue, new byte[] { 1 }, token);
        });

        var partitions = await PartitionsAsync("last_partition");
        Assert.DoesNotContain(partitions, partition => partition.Upper > 18446744073709551616m);
    }

    [PostgreSqlFact]
    public async Task A_partition_left_pending_detach_and_a_removable_one_are_both_removed_by_a_later_move()
    {
        var provider = database.Provider("pending_partition");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token), create: true);
        var span = Assert.Single(await PartitionsAsync("pending_partition")).Upper;
        await ExecuteAsync($"""
            UPDATE pending_partition.control SET sequence = {2 * span};
            CREATE TABLE pending_partition.journal_{span} PARTITION OF pending_partition.journal FOR VALUES FROM ({span}) TO ({2 * span})
            """);

        // A detach that ends after its first step, as when its connection is lost, leaves the partition
        // pending; PostgreSQL then refuses to detach any other partition of the journal concurrently.
        await using (var reader = await ConnectAsync())
        {
            await using var read = new NpgsqlCommand("BEGIN; LOCK TABLE pending_partition.journal IN ACCESS SHARE MODE", reader);
            await read.ExecuteNonQueryAsync();
            await using var detacher = await ConnectAsync();
            await using var timeout = new NpgsqlCommand("SET statement_timeout = '300ms'", detacher);
            await timeout.ExecuteNonQueryAsync();
            await using var detach = new NpgsqlCommand(
                $"ALTER TABLE pending_partition.journal DETACH PARTITION pending_partition.journal_{span} CONCURRENTLY", detacher);
            var stopped = await Assert.ThrowsAsync<PostgresException>(() => detach.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.QueryCanceled, stopped.SqlState);
        }

        Assert.Equal([span], await PendingAsync("pending_partition"));
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.MoveBaseAsync((ulong)(2 * span), new byte[] { 1 }, token));

        Assert.Empty(await PendingAsync("pending_partition"));
        Assert.DoesNotContain(await PartitionsAsync("pending_partition"), partition => partition.Upper <= 2 * span);
        Assert.Equal(0L, await CountAsync($"""
            SELECT count(*) FROM pg_class WHERE relnamespace = 'pending_partition'::regnamespace
                AND relname IN ('journal_0', 'journal_{span}')
            """));
    }

    [PostgreSqlFact]
    public async Task A_commit_that_crosses_into_the_next_partition_commits_while_another_connection_holds_the_lock_that_attaching_takes()
    {
        var provider = database.Provider("locked_partition");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token), create: true);
        var span = Assert.Single(await PartitionsAsync("locked_partition")).Upper;
        await ExecuteAsync($"UPDATE locked_partition.control SET sequence = {span - 2}");

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            // Ordinary commits do not conflict with this lock; attaching a partition does.
            await using var holder = await ConnectAsync();
            await using var hold = new NpgsqlCommand("BEGIN; LOCK TABLE locked_partition.journal IN SHARE UPDATE EXCLUSIVE MODE", holder);
            await hold.ExecuteNonQueryAsync(token);

            var crossing = Successes([ProviderWrites.Admission(1), ProviderWrites.Admission(2), ProviderWrites.Admission(3)]);
            Assert.Equal((ulong)span + 1, await session.CommitAsync((ulong)span - 2, 3, new byte[] { 2 }, crossing, ProgressReports.Ignored, token));
            Assert.Equal((ulong)span + 2, await session.CommitAsync(
                (ulong)span + 1, 4, new byte[] { 3 }, Successes([ProviderWrites.Admission(4)]), ProgressReports.Ignored, token));
        });

        await ProviderWrites.InSessionAsync(provider, (session, _) =>
        {
            Assert.Equal((ulong)span + 2, session.HeadAtOpen.Sequence);
            return Task.CompletedTask;
        });
    }

    private static LatticePersistenceDecision[] Successes(LatticePersistenceAdmission[] admissions) =>
        [.. admissions.Select(ProviderWrites.Success)];

    private static async Task<List<ulong>> SequencesAsync(ILatticePersistenceSession session, ulong after, ulong through, CancellationToken token)
    {
        var sequences = new List<ulong>();
        await foreach (var entry in session.ReadJournalAsync(after, through, token))
        {
            sequences.Add(entry.Sequence);
        }

        return sequences;
    }

    // The attached partitions of the journal, by the bounds PostgreSQL holds for them.
    private async Task<List<(decimal Lower, decimal Upper)>> PartitionsAsync(string schema)
    {
        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT (regexp_match(pg_get_expr(c.relpartbound, c.oid), 'FROM \(''(\d+)''\) TO \(''(\d+)''\)'))
            FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
            WHERE i.inhparent = '{schema}.journal'::regclass AND NOT i.inhdetachpending
            """, connection);
        var partitions = new List<(decimal, decimal)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var bounds = reader.GetFieldValue<string[]>(0);
            partitions.Add((decimal.Parse(bounds[0], CultureInfo.InvariantCulture), decimal.Parse(bounds[1], CultureInfo.InvariantCulture)));
        }

        return [.. partitions.Order()];
    }

    // The lower bounds of the partitions whose detach has not ended.
    private async Task<List<decimal>> PendingAsync(string schema)
    {
        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT substring(c.relname::text FROM '^journal_([0-9]+)$')::numeric
            FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
            WHERE i.inhparent = '{schema}.journal'::regclass AND i.inhdetachpending
            ORDER BY 1
            """, connection);
        var pending = new List<decimal>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            pending.Add(reader.GetDecimal(0));
        }

        return pending;
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<NpgsqlConnection> ConnectAsync()
    {
        var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        return connection;
    }
}
