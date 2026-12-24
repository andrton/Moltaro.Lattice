using System.Buffers;
using System.Data;
using System.Runtime.CompilerServices;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

// The saved base on the maintenance connection, fenced by the count of its transactions, and the partitions of the
// journal, each named for its lower bound (docs/design/checkpoint-and-load.md, "Base in PostgreSQL").
// _maintaining orders every use of the maintenance connection: a save, a move with its removal of
// partitions, a read of the journal for the base and the creation of partitions ahead. The set of the
// partitions has its own lock.
internal sealed partial class PostgreSqlSession
{
    // The sequences of one partition of the journal: 2^18, a power of two, so that the last partition
    // ends exactly at 2^64.
    internal const ulong PartitionSpan = 1UL << 18;

    // How far past the committed sequence partitions exist. Half a partition: the next partition is
    // created while commits fill the second half of the last one, 131,072 commits before it is needed.
    private const ulong PartitionLead = PartitionSpan / 2;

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

    // How long a statement on the maintenance connection waits for a lock before it gives up, so that a
    // lock another session holds on the journal or the base delays a checkpoint or the creation of a
    // partition, never a commit: no call of an application waits for that connection.
    private const string MaintenanceLockTimeout = "1s";

    // The send buffer of the maintenance connection when the connection string gives none. A save is silent at its end
    // until the store has taken what the system still holds of it, up to 4 MiB on Linux when nothing limits it. With this
    // value the silence was 2.5 s at 0.4 MiB/s, the slowest path that carries a statement in the default
    // PersistenceAttemptTimeout of 5 s.
    private const int MaintenanceSendBuffer = 512 * 1024;

    private readonly string _maintenanceConnectionString = WithSendBuffer(connectionString);

    private readonly SemaphoreSlim _maintaining = new(1, 1);

    // How long the creation of partitions in the background may take: the time the connection string gives a connection,
    // since no call of the engine, with a bound of its own, waits for it. A creation that lost its reply would hold
    // _maintaining for ever.
    private readonly TimeSpan _extendingTimeout = TimeSpan.FromSeconds(new NpgsqlConnectionStringBuilder(connectionString).Timeout);

    // Ends the creation of partitions in the background when the session closes.
    private readonly CancellationTokenSource _closing = new();

    // Opened by the first use and replaced after a failure; used under _maintaining, and disposed by the
    // close after the creation in the background has ended and the engine has made its last save or move.
    private NpgsqlConnection? _maintenance;

    // The transactions of the base this session last saw confirmed, as the generation in the row of the position counts
    // them (Count). Written under _maintaining, read by the check of the leadership beside it (ReadHeldAsync).
    private long _confirmedBase = baseTransactions;

    // The committed sequence: written after each commit, read by the creation of partitions ahead.
    private ulong _committed = head.Sequence;

    // The count of commits of _stored, for the save of the base, which runs beside the commits (Leader).
    private long _confirmedCommits = commits;

    // The creation of partitions in the background. Started only after a commit, which the engine makes
    // one at a time, and awaited by the close.
    private Task _extending = Task.CompletedTask;

    // Each image is copied into one buffer, which grows to the longest image and is reused for the next.
    public async IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var read = new NpgsqlCommand($"SELECT data FROM ONLY {schema}.base", connection);
        NpgsqlDataReader rows;
        try
        {
            rows = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not read the PostgreSQL base.", error);
        }

        try
        {
            var image = Array.Empty<byte>();
            while (true)
            {
                int length;
                try
                {
                    if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    length = checked((int)rows.GetBytes(0, 0, null, 0, 0));
                    if (image.Length < length)
                    {
                        image = new byte[Math.Max(length, 2 * image.Length)];
                    }

                    rows.GetBytes(0, 0, image, 0, length);
                }
                catch (Exception error)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw Unavailable("Could not read the PostgreSQL base.", error);
                }

                yield return new ReadOnlySequence<byte>(image, 0, length);
            }
        }
        finally
        {
            await EndAsync(rows, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask SaveBaseAsync(ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots,
        Action reportProgress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _maintaining.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var maintenance = await MaintenanceAsync(cancellationToken).ConfigureAwait(false);
            await using var batch = new NpgsqlBatch(maintenance);
            batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN"));
            var leader = Leader();
            batch.BatchCommands.Add(leader);
            batch.BatchCommands.Add(Count());
            if (!removedRootIds.IsEmpty)
            {
                var remove = new NpgsqlBatchCommand($"DELETE FROM ONLY {schema}.base WHERE root_id = ANY($1)");
                remove.Parameters.AddWithValue(removedRootIds.ToArray());
                batch.BatchCommands.Add(remove);
            }

            // Statements of at most LargeBytes of keys and images in the order of the roots, or one root alone.
            var largeProgress = Carried(roots.Span) > LargeBytes ? reportProgress : null;
            while (!roots.IsEmpty)
            {
                var count = 1;
                var bytes = Carried(roots.Span[0]);
                while (count < roots.Length && bytes + Carried(roots.Span[count]) <= LargeBytes)
                {
                    bytes += Carried(roots.Span[count]);
                    count++;
                }

                batch.BatchCommands.Add(Save(roots.Span[..count], largeProgress));
                roots = roots[count..];
            }

            batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
            await ExecuteMaintenanceAsync(batch, leader, "The save of the PostgreSQL base failed.", largeProgress, cancellationToken)
                .ConfigureAwait(false);
            Counted();
        }
        finally
        {
            _maintaining.Release();
        }
    }

    // One statement of a save. A later root of a key replaces an earlier one, in this statement as in a later one or a
    // later save. The stored key is the raw key with the byte 0 before it, or the byte 1 and the SHA-256 of a longer key.
    // It returns a row, so that a large save reports its progress (SendAsync).
    private NpgsqlBatchCommand Save(ReadOnlySpan<LatticeSavedRoot> roots, Action? reportProgress)
    {
        var source = roots.Length == 1
            ? "(VALUES ($1::integer, $2::bytea, $3::bigint, $4::bytea, 1::bigint))"
            : "unnest($1::integer[], $2::bytea[], $3::bigint[], $4::bytea[]) WITH ORDINALITY";
        var save = new NpgsqlBatchCommand($"""
            WITH saved AS (
                INSERT INTO {schema}.base (type_id, key, root_id, data)
                SELECT DISTINCT ON (r.type_id, r.stored) r.type_id, r.stored, r.root_id, r.data
                FROM (
                    SELECT u.type_id, u.root_id, u.data, u.place, CASE WHEN length(u.key) <= {LongestStoredKey}
                        THEN '\x00'::bytea || u.key ELSE '\x01'::bytea || sha256(u.key) END AS stored
                    FROM {source} AS u(type_id, key, root_id, data, place)
                ) AS r
                ORDER BY r.type_id, r.stored, r.place DESC
                ON CONFLICT (type_id, key) DO UPDATE SET root_id = EXCLUDED.root_id, data = EXCLUDED.data
                RETURNING 1)
            SELECT count(*) FROM saved
            """);
        if (roots.Length == 1)
        {
            save.Parameters.AddWithValue(roots[0].TypeId);
            save.Parameters.AddWithValue(Sent(roots[0].Key, reportProgress));
            save.Parameters.AddWithValue(roots[0].RootId);
            save.Parameters.AddWithValue(Sent(Image(roots[0]), reportProgress));
            return save;
        }

        var types = new int[roots.Length];
        var keys = new ReadOnlyMemory<byte>[roots.Length];
        var ids = new long[roots.Length];
        var images = new ReadOnlyMemory<byte>[roots.Length];
        for (var index = 0; index < roots.Length; index++)
        {
            types[index] = roots[index].TypeId;
            keys[index] = roots[index].Key;
            ids[index] = roots[index].RootId;
            images[index] = Image(roots[index]);
        }

        save.Parameters.AddWithValue(types);
        save.Parameters.AddWithValue(Sent(keys, reportProgress));
        save.Parameters.AddWithValue(ids);
        save.Parameters.AddWithValue(Sent(images, reportProgress));
        return save;
    }

    // The bytes a save carries: the keys of its roots and their images, each of which holds the key as well.
    private static long Carried(ReadOnlySpan<LatticeSavedRoot> roots)
    {
        var bytes = 0L;
        foreach (var root in roots)
        {
            bytes += Carried(root);
        }

        return bytes;
    }

    private static long Carried(LatticeSavedRoot root) => root.Key.Length + root.Image.Length;

    private static ReadOnlyMemory<byte> Image(LatticeSavedRoot root) =>
        root.Image.IsSingleSegment ? root.Image.First : root.Image.ToArray();

    public async ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _maintaining.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var maintenance = await MaintenanceAsync(cancellationToken).ConfigureAwait(false);
            await using (var batch = new NpgsqlBatch(maintenance))
            {
                batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN"));
                var leader = Leader();
                batch.BatchCommands.Add(leader);
                batch.BatchCommands.Add(Count());
                var move = Checked("base_position", 1, $"""
                    UPDATE ONLY {schema}.base_position SET sequence = $1, state = $2
                    WHERE sequence <= $1 AND $1 <= (SELECT sequence FROM ONLY {schema}.control)
                    """);
                move.Parameters.AddWithValue((decimal)sequence);
                move.Parameters.AddWithValue(state);
                batch.BatchCommands.Add(move);
                batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
                await ExecuteMaintenanceAsync(batch, leader, "The move of the PostgreSQL base position failed.", null, cancellationToken)
                    .ConfigureAwait(false);
                Counted();
            }

            // The position has moved: nothing after this point may fail the move.
            await TrimAsync(maintenance, sequence, cancellationToken).ConfigureAwait(false);
            await TryCreateAheadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _maintaining.Release();
        }
    }

    // For the open, on the connection of the leader before its first commit: creates the partitions that
    // the next PartitionLead sequences need, bounded only by the deadline of the open. A failure fails the
    // open.
    internal async ValueTask CreateAheadAtOpenAsync(CancellationToken cancellationToken) =>
        await CreateAheadAsync(connection, cancellationToken).ConfigureAwait(false);

    // After a commit, on its thread: when the partitions ahead of the committed sequence run short, starts
    // their creation in the background. The commit does not wait for it.
    private void AfterCommit(ulong committed)
    {
        Volatile.Write(ref _committed, committed);
        if (_extending.IsCompleted && !HasPartitionsAhead(committed))
        {
            _extending = Task.Run(ExtendAsync);
        }
    }

    private async Task ExtendAsync()
    {
        try
        {
            await _maintaining.WaitAsync(_closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            bound.CancelAfter(_extendingTimeout);
            await TryCreateAheadAsync(bound.Token).ConfigureAwait(false);
        }
        finally
        {
            _maintaining.Release();
        }
    }

    // Under _maintaining: the partitions ahead, on the maintenance connection. Best effort: a later commit
    // or move tries again.
    private async ValueTask TryCreateAheadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var maintenance = await MaintenanceAsync(cancellationToken).ConfigureAwait(false);
            await CreateAheadAsync(maintenance, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A lock not granted in time, a bound that passed, lost leadership, a lost connection or the close. A
            // failed DDL transaction leaves the connection in it, so the next use connects again.
            await DropMaintenanceAsync().ConfigureAwait(false);
        }
    }

    // The partitions from the one that holds the next sequence to the one that holds the sequence
    // PartitionLead past the committed one, each created when it is missing.
    private async ValueTask CreateAheadAsync(NpgsqlConnection target, CancellationToken cancellationToken)
    {
        var committed = Volatile.Read(ref _committed);
        if (committed == ulong.MaxValue)
        {
            return;
        }

        var last = LastAhead(committed);
        for (var lower = (committed + 1) / PartitionSpan * PartitionSpan; ; lower += PartitionSpan)
        {
            if (!HasPartition(lower))
            {
                await CreatePartitionAsync(target, lower, cancellationToken).ConfigureAwait(false);
            }

            // The last partition ends at 2^64, past which no lower bound is computed.
            if (last - lower < PartitionSpan)
            {
                return;
            }
        }
    }

    // One transaction that checks the leadership, so that a superseded master creates nothing, and that is counted with
    // those of the base: a store that lost a partition would refuse every commit that reaches it.
    private async ValueTask CreatePartitionAsync(NpgsqlConnection target, ulong lower, CancellationToken cancellationToken)
    {
        var upper = (decimal)lower + PartitionSpan;
        await using var batch = new NpgsqlBatch(target);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN"));
        batch.BatchCommands.Add(Leader());
        batch.BatchCommands.Add(Count());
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
        try
        {
            await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            Counted();
            AddPartition(lower);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.DuplicateTable)
        {
            // An earlier creation committed and its reply was lost. The transaction is aborted, so this one fails as
            // any other; the next begins after this partition.
            AddPartition(lower);
            throw;
        }
    }

    private void AddPartition(ulong lower)
    {
        lock (partitions)
        {
            partitions.Add(lower);
        }
    }

    private bool HasPartitionsAhead(ulong committed) =>
        committed == ulong.MaxValue || HasPartition(LastAhead(committed) / PartitionSpan * PartitionSpan);

    // The sequence PartitionLead past the committed one, or the last sequence when that would pass it.
    private static ulong LastAhead(ulong committed) =>
        ulong.MaxValue - committed < PartitionLead ? ulong.MaxValue : committed + PartitionLead;

    private bool HasPartition(ulong lower)
    {
        lock (partitions)
        {
            return partitions.Contains(lower);
        }
    }

    // Under _maintaining, after a move to the position given, while this session still leads the store:
    // removes every partition wholly at or below the position, and a table of a partition whose detach
    // ended before its drop. A partition left pending detach is finished first, since PostgreSQL detaches
    // no other partition of the journal concurrently while one is pending. Best effort: the position has
    // moved, so nothing here may fail the move; a removal that fails or waits for a lock longer than
    // MaintenanceLockTimeout is left to the next move.
    private async ValueTask TrimAsync(NpgsqlConnection maintenance, ulong position, CancellationToken cancellationToken)
    {
        try
        {
            var removable = new List<(string Name, ulong? Lower, bool Pending)>();
            await using (var find = new NpgsqlCommand($"""
                SELECT c.relname::text, substring(c.relname::text FROM '^journal_([0-9]+)$')::numeric, i.inhdetachpending
                FROM pg_class c
                LEFT JOIN pg_inherits i ON i.inhrelid = c.oid
                WHERE (SELECT number FROM ONLY {schema}.leadership) = $4
                    AND c.relnamespace = to_regnamespace($1)
                    AND c.relkind = 'r' AND c.relname::text ~ '^journal_[0-9]+$'
                    AND (i.inhrelid IS NULL OR (i.inhparent = to_regclass($1 || '.journal')
                        AND substring(c.relname::text FROM '^journal_([0-9]+)$')::numeric + $2 <= $3 + 1))
                ORDER BY i.inhdetachpending IS NOT TRUE, 2
                """, maintenance))
            {
                find.Parameters.AddWithValue(schema);
                find.Parameters.AddWithValue((decimal)PartitionSpan);
                find.Parameters.AddWithValue((decimal)position);
                find.Parameters.AddWithValue(leadershipNumber);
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
            // A lock not granted within the timeout, or a partition another statement changed. Each of
            // these statements is a transaction of its own, so the connection stays usable.
        }
        catch (Exception)
        {
            // The connection failed or the move was cancelled after its commit: the next use connects again.
            await DropMaintenanceAsync().ConfigureAwait(false);
        }

        static async Task RunAsync(NpgsqlConnection maintenance, string sql, CancellationToken cancellationToken)
        {
            await using var command = new NpgsqlCommand(sql, maintenance);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Raises an error unless this session holds the leadership, then until COMMIT, and the store holds every commit it
    // saw confirmed: a failover can lose one and keep the number, and this connection may meet that store first (Holds).
    // The count is read here, after the caller gave the rows, whose commits were confirmed before; commits run beside a
    // save, so the store may hold more. The control row is not locked, or every commit would wait for the save: while
    // the number stands, its count only grows.
    private NpgsqlBatchCommand Leader()
    {
        var leader = new NpgsqlBatchCommand($"""
            WITH held AS (SELECT number FROM ONLY {schema}.leadership WHERE number = $1 FOR SHARE)
            SELECT CASE WHEN count(*) = 1 AND (SELECT commits FROM ONLY {schema}.control) >= $2 THEN 0
                ELSE ('another master leads this store, or it lost a commit: ' || count(*))::integer END
            FROM held
            """);
        leader.Parameters.AddWithValue(leadershipNumber);
        leader.Parameters.AddWithValue(Volatile.Read(ref _confirmedCommits));
        return leader;
    }

    // Under _maintaining, or at the open: advances the count of the transactions of the base, holds its row until COMMIT,
    // and raises an error when the count is not the one this session last saw confirmed. So a transaction of an earlier
    // connection that comes late changes nothing: the connection after it has advanced the count.
    private NpgsqlBatchCommand Count()
    {
        var count = Checked("base_position", 1, $"""
            UPDATE ONLY {schema}.base_position SET generation = generation + 1 WHERE generation = $1
            """);
        count.Parameters.AddWithValue(_confirmedBase);
        return count;
    }

    // Once the transaction that Count advanced is confirmed. One whose reply was lost is not counted here, though the store
    // may hold it: the next connection reads the count.
    private void Counted() => Volatile.Write(ref _confirmedBase, _confirmedBase + 1);

    // Under _maintaining: the maintenance connection, opened when there is none by a transaction that advances the count of
    // the transactions of the base. It checks the leadership, so that a superseded master never shuts out the connection of
    // the master that leads, and that the store holds every transaction of the base this session saw confirmed: a checkpoint
    // copies only what changed since what was confirmed and forgets what it saved, so on a store that lost some of it, it
    // would save too little. It writes no row of the base, so it does not check the commits; every save and move does
    // (Leader). It waits for a base transaction still open on the server, at most MaintenanceLockTimeout.
    private async ValueTask<NpgsqlConnection> MaintenanceAsync(CancellationToken cancellationToken)
    {
        if (_maintenance is { State: ConnectionState.Open } open)
        {
            return open;
        }

        await DropMaintenanceAsync().ConfigureAwait(false);
        NpgsqlConnection opened;
        try
        {
            opened = await ConnectAsync(_maintenanceConnectionString, $"SET lock_timeout = '{MaintenanceLockTimeout}';", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not connect to the PostgreSQL store for its base.", error);
        }

        try
        {
            await using var next = new NpgsqlCommand($"""
                WITH held AS (SELECT number FROM ONLY {schema}.leadership WHERE number = $1 FOR SHARE)
                UPDATE ONLY {schema}.base_position SET generation = generation + 1
                WHERE (SELECT count(*) FROM held) = 1 AND generation >= $2
                RETURNING generation
                """, opened);
            next.Parameters.AddWithValue(leadershipNumber);
            next.Parameters.AddWithValue(_confirmedBase);
            if (await next.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long counted)
            {
                throw LeadershipLost();
            }

            Volatile.Write(ref _confirmedBase, counted);
            _maintenance = opened;
            return opened;
        }
        catch (Exception error)
        {
            await opened.DisposeAsync().ConfigureAwait(false);
            if (error is LatticeException)
            {
                throw;
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not count the new connection for the PostgreSQL base.", error);
        }
    }

    private static string WithSendBuffer(string connectionString)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        if (settings.SocketSendBufferSize == 0)
        {
            settings.SocketSendBufferSize = MaintenanceSendBuffer;
        }

        return settings.ConnectionString;
    }

    // A failed save or move rolls back with its connection, which the next one replaces. Only an
    // error that names a statement proves that nothing committed (Rejection); after any other failure
    // the transaction may have reached its COMMIT. The maintenance connection holds
    // no lock of the leadership: only the check of the number tells that another master leads.
    private async ValueTask ExecuteMaintenanceAsync(NpgsqlBatch batch, NpgsqlBatchCommand leader, string failure,
        Action? reportProgress, CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(batch, reportProgress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await DropMaintenanceAsync().ConfigureAwait(false);
            if (Rejection(error) is { } rejected)
            {
                // The failed cast is how the check says that this session leads no more; any other error says nothing of it.
                var lost = ReferenceEquals(rejected.BatchCommand, leader) && rejected.SqlState == PostgresErrorCodes.InvalidTextRepresentation;
                throw lost ? LeadershipLost(error) : Unavailable(failure, error);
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
