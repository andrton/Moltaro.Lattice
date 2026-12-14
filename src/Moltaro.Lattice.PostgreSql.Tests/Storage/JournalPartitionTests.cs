using System.Globalization;
using Moltaro.Lattice.TestSupport.Persistence;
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
            Assert.Equal(3UL, await session.CommitAsync(0, 3, new byte[] { 1 }, Successes(admissions[..3]), token));
        }, create: true);

        var first = Assert.Single(await PartitionsAsync("partitions"));
        Assert.Equal(0m, first.Lower);
        var span = first.Upper;

        // Two sequences before the end of the first partition, a group then crosses into the next.
        await ExecuteAsync($"UPDATE partitions.control SET sequence = {span - 3}");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            var last = (ulong)(span + 1);
            Assert.Equal(last, await session.CommitAsync((ulong)(span - 3), 7, new byte[] { 2 }, Successes(admissions[3..]), token));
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
    public async Task A_lock_held_on_the_journal_makes_the_removal_give_up_and_a_later_move_finishes_it()
    {
        var provider = database.Provider("held_partition");
        // A store that has committed holds an admission state; only then may its sequence be moved ahead.
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, token), create: true);
        var span = Assert.Single(await PartitionsAsync("held_partition")).Upper;
        await ExecuteAsync($"UPDATE held_partition.control SET sequence = {span}");

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal((ulong)span + 1, await session.CommitAsync(
                (ulong)span, 1, new byte[] { 1 }, Successes([ProviderWrites.Admission(1)]), token));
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
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, token), create: true);
        await ExecuteAsync("UPDATE last_partition.control SET sequence = 18446744073709551613");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            var group = Successes([ProviderWrites.Admission(1), ProviderWrites.Admission(2)]);
            Assert.Equal(ulong.MaxValue, await session.CommitAsync(ulong.MaxValue - 2, 2, new byte[] { 1 }, group, token));
            await session.MoveBaseAsync(ulong.MaxValue, new byte[] { 1 }, token);
        });

        var partitions = await PartitionsAsync("last_partition");
        Assert.DoesNotContain(partitions, partition => partition.Upper > 18446744073709551616m);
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

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await ConnectAsync();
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
