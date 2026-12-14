using System.Buffers;
using System.Data;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;

namespace Moltaro.Lattice.PostgreSql;

// The saved base and the partitions of the journal (docs/design/checkpoint-and-load.md, "Base in
// PostgreSQL"). A save or a move of the base runs on a connection of its own, the maintenance
// connection, so that it never waits for a commit of the journal on the connection of the leader, nor
// a commit for it; each is one transaction that checks the leadership number, as a commit does.
//
// The journal is partitioned by ranges of PartitionSpan sequences, each partition named for its lower
// bound. A commit creates the partition its sequences need, as a plain table with the CHECK of its range
// that is then attached, so that no lock on the journal stalls other commits. A move of the base detaches
// each partition wholly at or below its position concurrently and drops it. Every statement that changes
// the partitions waits for a lock at most DdlLockTimeout; a removal that gives up is finished by a later
// move, a creation that gives up fails its commit. Receipts keep their own retention.
// _ddl orders the creation and the removal of partitions within this process; the set of the partitions
// is read under its own lock by both connections.
internal sealed partial class PostgreSqlSession
{
    // The sequences of one partition of the journal: 2^18, a power of two, so that the last partition
    // ends exactly at 2^64.
    internal const ulong PartitionSpan = 1UL << 18;

    // The table of the base leaves a tenth of each page free, so that an image saved again can stay on
    // its page as a heap-only tuple; it is vacuumed after a twentieth of its rows changed rather than a
    // fifth, since a checkpoint rewrites many of them. Its images are compressed with lz4 when they are
    // stored out of line (the column is created so). Measured on images of 8 KiB and 64 KiB read by a
    // binary COPY: lz4 read in 0.59 of the time of the default compression and took 1.1 to 1.3 times its
    // space; uncompressed external storage read as fast as lz4 but took 2.7 to 3 times the space; images
    // kept inline read in 0.77 of the time at 8 KiB and cannot hold 64 KiB. Images below about 2 KiB, which
    // the reference fixture has, stay inline in every form.
    internal const string BaseStorage = "fillfactor = 90, autovacuum_vacuum_scale_factor = 0.05, autovacuum_analyze_scale_factor = 0.05";

    // The longest key the primary key of the base holds as it is; a longer one is held as its SHA-256. A
    // B-tree entry holds about a third of a page. The first byte of the stored key says which form it is,
    // so that a short key can never equal the digest of a long one.
    private const int LongestStoredKey = 2048;

    // How long a statement that changes the partitions waits for a lock before it gives up, so that a lock
    // another session holds on the journal never stalls its commits for longer.
    private const string DdlLockTimeout = "1s";

    private readonly SemaphoreSlim _ddl = new(1, 1);

    // Opened by the first save or move and replaced after a failure. Used by one save or move at a time,
    // as the engine calls them, and disposed by the close, which the engine calls after the last of them.
    private NpgsqlConnection? _maintenance;

    public async IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NpgsqlBinaryExporter export;
        try
        {
            export = await connection.BeginBinaryExportAsync(
                $"COPY (SELECT data FROM ONLY {schema}.base) TO STDOUT (FORMAT BINARY)", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not read the PostgreSQL base.", error);
        }

        await using (export.ConfigureAwait(false))
        {
            while (true)
            {
                byte[]? image;
                try
                {
                    image = await export.StartRowAsync(cancellationToken).ConfigureAwait(false) == -1
                        ? null
                        : await export.ReadAsync<byte[]>(NpgsqlDbType.Bytea, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw Unavailable("Could not read the PostgreSQL base.", error);
                }

                if (image is null)
                {
                    break;
                }

                yield return new ReadOnlySequence<byte>(image);
            }
        }
    }

    public async ValueTask SaveBaseAsync(ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var types = new int[roots.Length];
        var keys = new byte[roots.Length][];
        var ids = new long[roots.Length];
        var images = new ReadOnlyMemory<byte>[roots.Length];
        for (var index = 0; index < roots.Length; index++)
        {
            var root = roots.Span[index];
            types[index] = root.TypeId;
            keys[index] = StoredKey(root.Key.Span);
            ids[index] = root.RootId;
            images[index] = root.Image.IsSingleSegment ? root.Image.First : root.Image.ToArray();
        }

        var maintenance = await MaintenanceAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(maintenance);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN"));
        batch.BatchCommands.Add(Leader());
        if (!removedRootIds.IsEmpty)
        {
            var remove = new NpgsqlBatchCommand($"DELETE FROM ONLY {schema}.base WHERE root_id = ANY($1)");
            remove.Parameters.AddWithValue(removedRootIds.ToArray());
            batch.BatchCommands.Add(remove);
        }

        // A later root of a key in one save replaces an earlier one, as a later save does.
        if (!roots.IsEmpty)
        {
            var save = new NpgsqlBatchCommand($"""
                INSERT INTO {schema}.base (type_id, key, root_id, data)
                SELECT DISTINCT ON (r.type_id, r.key) r.type_id, r.key, r.root_id, r.data
                FROM unnest($1::integer[], $2::bytea[], $3::bigint[], $4::bytea[]) WITH ORDINALITY AS r(type_id, key, root_id, data, place)
                ORDER BY r.type_id, r.key, r.place DESC
                ON CONFLICT (type_id, key) DO UPDATE SET root_id = EXCLUDED.root_id, data = EXCLUDED.data
                """);
            save.Parameters.AddWithValue(types);
            save.Parameters.AddWithValue(keys);
            save.Parameters.AddWithValue(ids);
            save.Parameters.AddWithValue(images);
            batch.BatchCommands.Add(save);
        }

        batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
        await ExecuteMaintenanceAsync(batch, "The save of the PostgreSQL base failed.", cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var maintenance = await MaintenanceAsync(cancellationToken).ConfigureAwait(false);
        await using (var batch = new NpgsqlBatch(maintenance))
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN"));
            batch.BatchCommands.Add(Leader());
            var move = Checked("base_position", 1, $"""
                UPDATE ONLY {schema}.base_position SET sequence = $1, state = $2
                WHERE sequence <= $1 AND $1 <= (SELECT sequence FROM ONLY {schema}.control)
                """);
            move.Parameters.AddWithValue((decimal)sequence);
            move.Parameters.AddWithValue(state);
            batch.BatchCommands.Add(move);
            batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
            await ExecuteMaintenanceAsync(batch, "The move of the PostgreSQL base position failed.", cancellationToken).ConfigureAwait(false);
        }

        await TrimAsync(sequence, cancellationToken).ConfigureAwait(false);
    }

    // Under _ddl, on the connection of the leader, before a commit: the partitions that hold the sequences
    // given, created when they are missing. Rare: once every PartitionSpan sequences.
    private async ValueTask EnsurePartitionsAsync(ulong first, ulong last, CancellationToken cancellationToken)
    {
        for (var lower = first / PartitionSpan * PartitionSpan; ; lower += PartitionSpan)
        {
            if (!Holds(lower))
            {
                await _ddl.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!Holds(lower))
                    {
                        await CreatePartitionAsync(lower, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _ddl.Release();
                }
            }

            // The last partition ends at 2^64, past which no lower bound is computed.
            if (last - lower < PartitionSpan)
            {
                return;
            }
        }
    }

    private async ValueTask CreatePartitionAsync(ulong lower, CancellationToken cancellationToken)
    {
        var upper = (decimal)lower + PartitionSpan;
        await using var batch = new NpgsqlBatch(connection);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN"));
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"SET LOCAL lock_timeout = '{DdlLockTimeout}'"));
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"""
            CREATE TABLE {schema}.journal_{lower} (LIKE {schema}.journal INCLUDING DEFAULTS INCLUDING CONSTRAINTS)
            """));
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"""
            ALTER TABLE {schema}.journal_{lower} ADD CHECK (sequence >= {lower} AND sequence < {upper})
            """));
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"""
            ALTER TABLE {schema}.journal ATTACH PARTITION {schema}.journal_{lower} FOR VALUES FROM ({lower}) TO ({upper})
            """));
        batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
        await ExecuteAsync(batch, cancellationToken).ConfigureAwait(false);
        lock (partitions)
        {
            partitions.Add(lower);
        }
    }

    private bool Holds(ulong lower)
    {
        lock (partitions)
        {
            return partitions.Contains(lower);
        }
    }

    // After a move to the position given: removes every partition wholly at or below it, and a table of a
    // partition whose detach ended before its drop. Best effort: the position has moved, so nothing here
    // may fail the move; a removal that fails, waits for a lock longer than DdlLockTimeout or meets a
    // commit creating a partition is left to the next move.
    private async ValueTask TrimAsync(ulong position, CancellationToken cancellationToken)
    {
        if (!await _ddl.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var maintenance = await MaintenanceAsync(cancellationToken).ConfigureAwait(false);
            var removable = new List<(string Name, ulong? Lower, bool Pending)>();
            await using (var find = new NpgsqlCommand($"""
                SELECT c.relname::text, substring(c.relname::text FROM '^journal_([0-9]+)$')::numeric, i.inhdetachpending
                FROM pg_class c
                LEFT JOIN pg_inherits i ON i.inhrelid = c.oid
                WHERE c.relnamespace = to_regnamespace($1)
                    AND c.relkind = 'r' AND c.relname::text ~ '^journal_[0-9]+$'
                    AND (i.inhrelid IS NULL OR (i.inhparent = to_regclass($1 || '.journal')
                        AND substring(c.relname::text FROM '^journal_([0-9]+)$')::numeric + $2 <= $3 + 1))
                """, maintenance))
            {
                find.Parameters.AddWithValue(schema);
                find.Parameters.AddWithValue((decimal)PartitionSpan);
                find.Parameters.AddWithValue((decimal)position);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var attached = !reader.IsDBNull(2);
                    removable.Add((reader.GetString(0), attached ? (ulong)reader.GetDecimal(1) : null, attached && reader.GetBoolean(2)));
                }
            }

            foreach (var (name, lower, pending) in removable)
            {
                if (lower is { } attached)
                {
                    var detach = pending ? "FINALIZE" : "CONCURRENTLY";
                    await RunAsync(maintenance, $"ALTER TABLE {schema}.journal DETACH PARTITION {schema}.{name} {detach}", cancellationToken)
                        .ConfigureAwait(false);
                    lock (partitions)
                    {
                        partitions.Remove(attached);
                    }
                }

                await RunAsync(maintenance, $"DROP TABLE {schema}.{name}", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (PostgresException)
        {
            // A lock not granted within the timeout, or a partition another statement changed: the next
            // move tries again.
        }
        catch (Exception)
        {
            // The connection failed or the move was cancelled after its commit: the next move connects again.
            await DropMaintenanceAsync().ConfigureAwait(false);
        }
        finally
        {
            _ddl.Release();
        }

        static async Task RunAsync(NpgsqlConnection maintenance, string sql, CancellationToken cancellationToken)
        {
            await using var command = new NpgsqlCommand(sql, maintenance);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Raises an error unless this session still holds the leadership, and holds it until COMMIT.
    private NpgsqlBatchCommand Leader()
    {
        var leader = new NpgsqlBatchCommand($"""
            WITH held AS (SELECT number FROM ONLY {schema}.leadership WHERE number = $1 FOR SHARE)
            SELECT CASE count(*) WHEN 1 THEN 0 ELSE ('another master leads this store: ' || count(*))::integer END
            FROM held
            """);
        leader.Parameters.AddWithValue(leadershipNumber);
        return leader;
    }

    // A raw key with the byte 0 before it, or the byte 1 and the SHA-256 of a longer key.
    private static byte[] StoredKey(ReadOnlySpan<byte> key)
    {
        if (key.Length <= LongestStoredKey)
        {
            var stored = new byte[key.Length + 1];
            key.CopyTo(stored.AsSpan(1));
            return stored;
        }

        var digest = new byte[SHA256.HashSizeInBytes + 1];
        digest[0] = 1;
        SHA256.HashData(key, digest.AsSpan(1));
        return digest;
    }

    private async ValueTask<NpgsqlConnection> MaintenanceAsync(CancellationToken cancellationToken)
    {
        if (_maintenance is { State: ConnectionState.Open } open)
        {
            return open;
        }

        await DropMaintenanceAsync().ConfigureAwait(false);
        var maintenance = new NpgsqlConnection(connectionString);
        Task? negotiation = null;
        try
        {
            negotiation = maintenance.OpenAsync(cancellationToken);
            await negotiation.WaitAsync(cancellationToken).ConfigureAwait(false);
            negotiation = null;
            await using var setup = new NpgsqlCommand($"""
                SET search_path = pg_catalog;
                SET synchronous_commit = on;
                SET lock_timeout = '{DdlLockTimeout}'
                """, maintenance);
            await setup.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (negotiation is null)
            {
                await maintenance.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _ = LatticePostgreSqlProvider.DisposeAfterNegotiationAsync(negotiation, maintenance);
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not connect to the PostgreSQL store for its base.", error);
        }

        _maintenance = maintenance;
        return maintenance;
    }

    // A failed save or move rolls back with its connection, which the next one replaces. Only an
    // error the server reported proves that nothing committed; after a lost connection or a
    // cancellation the transaction may have reached its COMMIT.
    private async ValueTask ExecuteMaintenanceAsync(NpgsqlBatch batch, string failure, CancellationToken cancellationToken)
    {
        try
        {
            await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await DropMaintenanceAsync().ConfigureAwait(false);
            if (error is PostgresException { InvariantSeverity: "ERROR" })
            {
                throw Unavailable(failure, error);
            }

            throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, failure, error);
        }
    }

    private async ValueTask DropMaintenanceAsync()
    {
        if (_maintenance is { } maintenance)
        {
            _maintenance = null;
            await maintenance.DisposeAsync().ConfigureAwait(false);
        }
    }
}
