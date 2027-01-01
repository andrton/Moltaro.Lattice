using System.Buffers;
using System.Runtime.CompilerServices;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

// The saved base on the maintenance connection, fenced by the count of its transactions, and the partitions of the
// journal, each named for its lower bound (docs/design/checkpoint-and-load.md, "Base in PostgreSQL"). Every use of that
// connection is a turn (PostgreSqlSession.Maintenance.cs). The set of the partitions has its own lock.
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

    // How long the creation of partitions in the background may take: the time the connection string gives a connection,
    // since no call of the engine, with a bound of its own, waits for it. A creation that lost its reply would keep its turn
    // for ever.
    private readonly TimeSpan _extendingTimeout = TimeSpan.FromSeconds(new NpgsqlConnectionStringBuilder(connectionString).Timeout);

    // Ends the creation of partitions in the background when the session closes.
    private readonly CancellationTokenSource _closing = new();

    // The committed sequence: written after each confirmed commit, read by the creation of partitions ahead. A group settled
    // after its reply was lost shows with the next commit; the partitions reach far past it (PartitionLead).
    private ulong _committed = head.Sequence;

    // The creation of partitions in the background. Started only after a commit, which the engine makes
    // one at a time, and awaited by the close.
    private Task _extending = Task.CompletedTask;

    // Each image is copied into one buffer, which grows to the longest image and is reused for the next.
    public async IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var leading = LeadingAtOpen();
        var read = new NpgsqlCommand($"SELECT data FROM ONLY {schema}.base");
        StoreRows rows;
        try
        {
            rows = await leading.StartReadAsync(read, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not read the PostgreSQL base.", error);
        }

        await using (rows.ConfigureAwait(false))
        {
            var image = Array.Empty<byte>();
            while (true)
            {
                int length;
                try
                {
                    if (!await rows.ReadAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    length = checked((int)rows.Reader.GetBytes(0, 0, null, 0, 0));
                    if (image.Length < length)
                    {
                        image = new byte[Math.Max(length, 2 * image.Length)];
                    }

                    rows.Reader.GetBytes(0, 0, image, 0, length);
                }
                catch (Exception error)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw Unavailable("Could not read the PostgreSQL base.", error);
                }

                yield return new ReadOnlySequence<byte>(image, 0, length);
            }
        }
    }

    public async ValueTask SaveBaseAsync(ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots,
        Action reportProgress, CancellationToken cancellationToken)
    {
        using var turn = await MaintainAsync(cancellationToken).ConfigureAwait(false);
        var maintenance = await turn.ConnectAsync().ConfigureAwait(false);
        await using var batch = new NpgsqlBatch();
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

        // The look behind the count that the save read (Count). The turn ends at the same token, so the driver has its own. The
        // save returns with the driver, which has the images.
        cancellationToken.ThrowIfCancellationRequested();
        var driving = new CancellationTokenSource();
        var sent = SendAsync(maintenance, batch, largeProgress, driving.Token).AsTask();
        await sent.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!sent.IsCompleted)
        {
            _ = StoreConnection.CancelAsync(driving);
        }

        await EndOfBaseAsync(sent, maintenance, batch, leader, "The save of the PostgreSQL base failed.", cancellationToken).ConfigureAwait(false);
    }

    // One statement of a save. A later root of a key replaces an earlier one, in this statement as in a later one or a
    // later save. The stored key is the raw key with the byte 0 before it, or the byte 1 and the SHA-256 of a longer key.
    // It returns a column and no row, so that a large save reports its progress (StoreConnection.ReadEachAsync).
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
                ON CONFLICT (type_id, key) DO UPDATE SET root_id = EXCLUDED.root_id, data = EXCLUDED.data)
            SELECT 0 WHERE false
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
        using var turn = await MaintainAsync(cancellationToken).ConfigureAwait(false);
        var maintenance = await turn.ConnectAsync().ConfigureAwait(false);
        var batch = new NpgsqlBatch();
        batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN"));
        var leader = Leader();
        batch.BatchCommands.Add(leader);
        batch.BatchCommands.Add(Count());
        var move = Checked("base_position", 1, $"""
            UPDATE ONLY {schema}.base_position SET sequence = $1, state = $2
            WHERE sequence <= $1 AND $1 <= (SELECT sequence FROM ONLY {schema}.control)
            """);
        move.Parameters.AddWithValue((decimal)sequence);

        // A copy, since the driver may still send it when the move returns at its token.
        move.Parameters.AddWithValue(state.ToArray());
        batch.BatchCommands.Add(move);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
        var sent = maintenance.ChangeAsync(batch, cancellationToken);
        await EndOfBaseAsync(sent, maintenance, batch, leader, "The move of the PostgreSQL base position failed.", cancellationToken)
            .ConfigureAwait(false);

        // The position has moved: nothing after this point may fail the move, and the token only ends it.
        await TrimAsync(maintenance, sequence, cancellationToken).ConfigureAwait(false);
        await TryCreateAheadAsync(turn, cancellationToken).ConfigureAwait(false);
    }

    // For the open, on the connection of the leader before its first commit: creates the partitions that
    // the next PartitionLead sequences need, bounded only by the deadline of the open. A failure fails the
    // open.
    internal async ValueTask CreateAheadAtOpenAsync(CancellationToken cancellationToken) =>
        await CreateAheadAsync(LeadingAtOpen(), cancellationToken).ConfigureAwait(false);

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
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        MaintenanceTurn turn;
        try
        {
            turn = await MaintainAsync(bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using (turn)
        {
            bound.CancelAfter(_extendingTimeout);
            await TryCreateAheadAsync(turn, bound.Token).ConfigureAwait(false);
        }
    }

    // In the turn given: the partitions ahead. Best effort: a later commit or move tries again.
    private async ValueTask TryCreateAheadAsync(MaintenanceTurn turn, CancellationToken cancellationToken)
    {
        try
        {
            var maintenance = await turn.ConnectAsync().ConfigureAwait(false);
            await CreateAheadAsync(maintenance, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A lock not granted in time, a bound that passed, lost leadership, a lost connection or the close. A
            // failed DDL transaction leaves the connection in it, so the next use connects again.
            turn.LetGo();
        }
    }

    // The partitions from the one that holds the next sequence to the one that holds the sequence
    // PartitionLead past the committed one, each created when it is missing.
    private async ValueTask CreateAheadAsync(StoreConnection target, CancellationToken cancellationToken)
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
    private async ValueTask CreatePartitionAsync(StoreConnection target, ulong lower, CancellationToken cancellationToken)
    {
        var upper = (decimal)lower + PartitionSpan;
        var batch = new NpgsqlBatch();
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
            await target.ChangeAsync(batch, cancellationToken).ConfigureAwait(false);
            Counted(cancellationToken);
            AddPartition(lower);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.DuplicateTable)
        {
            // An earlier creation committed and its reply was lost. It is as durable as a confirmed one: the count of this
            // connection was confirmed after it, so it lies behind it in the log. The transaction is aborted, so this one
            // fails as any other; the next begins after this partition.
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

    // In the turn of a move to the position given, after it, while this session still leads the store:
    // removes every partition wholly at or below the position, and a table of a partition whose detach
    // ended before its drop. A partition left pending detach is finished first, since PostgreSQL detaches
    // no other partition of the journal concurrently while one is pending. Best effort: the position has
    // moved, so nothing here may fail the move; a removal that fails or waits for a lock longer than
    // MaintenanceLockTimeout is left to the next move.
    private async ValueTask TrimAsync(StoreConnection maintenance, ulong position, CancellationToken cancellationToken)
    {
        try
        {
            var find = new NpgsqlCommand($"""
                SELECT c.relname::text, substring(c.relname::text FROM '^journal_([0-9]+)$')::numeric, i.inhdetachpending
                FROM pg_class c
                LEFT JOIN pg_inherits i ON i.inhrelid = c.oid
                WHERE (SELECT number FROM ONLY {schema}.leadership) = $4
                    AND c.relnamespace = to_regnamespace($1)
                    AND c.relkind = 'r' AND c.relname::text ~ '^journal_[0-9]+$'
                    AND (i.inhrelid IS NULL OR (i.inhparent = to_regclass($1 || '.journal')
                        AND substring(c.relname::text FROM '^journal_([0-9]+)$')::numeric + $2 <= $3 + 1))
                ORDER BY i.inhdetachpending IS NOT TRUE, 2
                """);
            find.Parameters.AddWithValue(schema);
            find.Parameters.AddWithValue((decimal)PartitionSpan);
            find.Parameters.AddWithValue((decimal)position);
            find.Parameters.AddWithValue(leadershipNumber);
            var removable = await maintenance.ReadAnswerAsync(find, ReadRemovableAsync, cancellationToken).ConfigureAwait(false);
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
            // The connection failed, or the move was cancelled after its commit, or a synchronous standby did not confirm a
            // removal: the next use connects again.
            maintenance.LetGo();
        }

        static async Task<List<(string Name, ulong? Lower, bool Pending)>> ReadRemovableAsync(NpgsqlDataReader reader, CancellationToken token)
        {
            var tables = new List<(string Name, ulong? Lower, bool Pending)>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var attached = !reader.IsDBNull(2);
                tables.Add((reader.GetString(0), attached ? (ulong)reader.GetDecimal(1) : null, attached && reader.GetBoolean(2)));
            }

            return tables;
        }

        static async Task RunAsync(StoreConnection maintenance, string sql, CancellationToken cancellationToken)
        {
            var command = new NpgsqlCommand(sql);
            await maintenance.ChangeAsync(command, cancellationToken).ConfigureAwait(false);
        }
    }

    // The end of a save or a move that was sent. After a failure the next one opens a connection of its own. The maintenance
    // connection holds no lock of the leadership: only the check of the number tells that another master leads.
    private async ValueTask EndOfBaseAsync(Task sent, StoreConnection maintenance, NpgsqlBatch batch, NpgsqlBatchCommand leader, string failure,
        CancellationToken cancellationToken)
    {
        try
        {
            await sent.ConfigureAwait(false);
            Counted(cancellationToken);
        }
        catch (Exception error)
        {
            var rejected = await maintenance.RolledBackAsync(batch, error, cancellationToken).ConfigureAwait(false);
            maintenance.LetGo();
            if (rejected is null)
            {
                throw StoreConnection.Unconfirmed(error);
            }

            throw FailedCheck(rejected, leader) ? LeadershipLost(error) : Unavailable(failure, error);
        }
    }
}
