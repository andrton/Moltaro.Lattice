using Npgsql;
using NpgsqlTypes;

namespace Moltaro.Lattice.PostgreSql;

// One dedicated connection owns the store's advisory lock, and the leadership number binds the session to this acquisition.
// The engine makes one call at a time and closes once, but one it gave up can still be out beside the next: _gate protects
// what both could change (PostgreSqlSession.Calls.cs). A group is one transaction sent with its COMMIT in one round trip
// (docs/design/operation-retry-protocol.md#one-durable-transition); docs/design/milestone-1-engine-contract.md, "How a
// failure of the store ends", says how a failure is told.
internal sealed partial class PostgreSqlSession(
    StoreConnection connection, string connectionString, string schema, byte[] catalog, long leadershipNumber,
    LatticePersistenceHead head, long commits, long baseTransactions, HashSet<ulong> partitions) : ILatticePersistenceSession
{
    // The first key of the advisory lock of a store: "LATT". The second is the OID of its schema.
    internal const int LockNamespace = 0x4C415454;

    // The engine groups up to 32 operations. One statement handles that ordinary
    // group and at most 2 MiB of journal payload, well below PostgreSQL's array
    // limit. Additional statements still belong to the same transaction.
    private const int RowsPerStatement = 32;
    private const int FragmentBytes = 64 * 1024;
    private const int GroupBytes = RowsPerStatement * FragmentBytes;

    // A group or a save that carries more is large: it reports its progress, of the bytes it sends (Sent) and of each
    // statement that completed (SendAsync). The payload of one statement, so that an ordinary group still goes out
    // with one Sync.
    private const int LargeBytes = GroupBytes;

    public ReadOnlyMemory<byte> Catalog { get; } = catalog;
    public LatticePersistenceHead HeadAtOpen { get; } = head;

    public async ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        Action reportProgress,
        CancellationToken cancellationToken)
    {
        // A call can begin after it was given up; then it touches nothing.
        cancellationToken.ThrowIfCancellationRequested();
        var successes = Validate(decisions.Span);
        if (ulong.MaxValue - expectedSequence < (uint)successes)
        {
            throw Unavailable("The journal sequence is exhausted.");
        }

        await using var batch = new NpgsqlBatch();
        batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN"));

        // The shared leadership lock precedes the control row and lasts through COMMIT.
        // A missing, duplicate or superseded leader cannot authorize the transition.
        var control = Checked("control", 1, $"""
            UPDATE ONLY {schema}.control
            SET sequence = sequence + $2, last_root_id = $3, admission_state = $4, commits = commits + 1
            WHERE (SELECT number FROM ONLY {schema}.leadership FOR SHARE) = $1
                AND sequence = $5 AND commits = $6 AND last_root_id <= $3 AND ($2 <> 0 OR last_root_id = $3)
            """);
        control.Parameters.AddWithValue(leadershipNumber);
        control.Parameters.AddWithValue(successes);
        control.Parameters.AddWithValue(lastRootId);
        control.Parameters.AddWithValue(admissionState);
        control.Parameters.AddWithValue((decimal)expectedSequence);
        batch.BatchCommands.Add(control);

        var remaining = successes;
        var largeProgress = Carried(decisions.Span) > LargeBytes ? reportProgress : null;
        while (!decisions.IsEmpty)
        {
            var count = 1;
            long bytes = decisions.Span[0].Outcome.Length;
            while (count < decisions.Length && count < RowsPerStatement &&
                bytes + decisions.Span[count].Outcome.Length <= GroupBytes)
            {
                bytes += decisions.Span[count].Outcome.Length;
                count++;
            }

            var group = decisions.Span[..count];
            var ids = InsertReceipts(batch, group, ref remaining, largeProgress);
            InsertJournal(batch, ids, group, largeProgress, cancellationToken);
            decisions = decisions[count..];
        }

        batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
        var committed = expectedSequence + (uint)successes;
        var (taken, stored, sent) = TakeForCommit(committed, lastRootId, cancellationToken);
        control.Parameters.AddWithValue(stored.Commits);
        try
        {
            await SendAsync(taken, batch, largeProgress, cancellationToken).ConfigureAwait(false);
            Committed(taken, sent, cancellationToken);
            return committed;
        }
        catch (Exception failure)
        {
            if (await taken.RolledBackAsync(batch, failure, cancellationToken).ConfigureAwait(false) is not { } error)
            {
                GiveBack(taken, cancellationToken);
                throw StoreConnection.Unconfirmed(failure);
            }

            var leads = !FailedCheck(error, control) || await StillLeadsAsync(taken, stored, cancellationToken).ConfigureAwait(false);
            RolledBack(taken, cancellationToken);
            throw leads ? Unavailable("PostgreSQL rolled back the group.", error) : LeadershipLost(error);
        }
    }

    private static int Validate(ReadOnlySpan<LatticePersistenceDecision> decisions)
    {
        var seen = decisions.Length > 1 ? new HashSet<LatticeOperationId>() : null;
        var successes = 0;
        foreach (var decision in decisions)
        {
            if (seen is not null && !seen.Add(decision.Admission.OperationId))
            {
                throw new ArgumentException("Supply only one decision per operation.", nameof(decisions));
            }

            if (decision.Admission.Fingerprint.Length != 32)
            {
                throw new ArgumentException("Supply a 32-byte fingerprint for every operation.", nameof(decisions));
            }

            if (decision.Effects.HasValue)
            {
                successes++;
            }
        }

        return successes;
    }

    // The bytes a group carries: its outcomes and its effects.
    private static long Carried(ReadOnlySpan<LatticePersistenceDecision> decisions)
    {
        var bytes = 0L;
        foreach (var decision in decisions)
        {
            bytes += decision.Outcome.Length + (decision.Effects?.Length ?? 0);
        }

        return bytes;
    }

    // A success takes its position from the new high-water mark of the control row,
    // in the engine's order. A duplicate ID violates the primary key and fails the group.
    private string[] InsertReceipts(NpgsqlBatch batch, ReadOnlySpan<LatticePersistenceDecision> group, ref int remaining,
        Action? reportProgress)
    {
        var count = group.Length;
        var ids = new string[count];
        var generations = new long[count];
        var fingerprints = new ReadOnlyMemory<byte>[count];
        var admitted = new long[count];
        var expires = new long[count];
        var offsets = new int?[count];
        var outcomes = new ReadOnlyMemory<byte>[count];
        for (var index = 0; index < count; index++)
        {
            var decision = group[index];
            ids[index] = decision.Admission.OperationId.ToString();
            generations[index] = decision.Admission.OperationId.Generation;
            fingerprints[index] = decision.Admission.Fingerprint;
            admitted[index] = decision.Admission.AdmittedAt.UtcTicks;
            expires[index] = decision.Admission.ExpiresAt.UtcTicks;
            outcomes[index] = decision.Outcome;
            if (decision.Effects.HasValue)
            {
                offsets[index] = --remaining;
            }
        }

        // A large outcome travels alone as a scalar. Array framing must not
        // reduce the maximum size of a stored outcome.
        var source = count == 1
            ? "(VALUES ($1::text, $2::bytea, $3::bigint, $4::bigint, $5::integer, $6::bytea, $7::bigint))"
            : "unnest($1::text[], $2::bytea[], $3::bigint[], $4::bigint[], $5::integer[], $6::bytea[], $7::bigint[])";
        var insert = Checked("receipts", count, $"""
            INSERT INTO {schema}.receipts (operation_id, generation, fingerprint, admitted_at, expires_at, sequence, outcome)
            SELECT d.id, d.generation, d.fingerprint, d.admitted, d.expires, c.sequence - d.remaining, d.result
            FROM {source} AS d(id, fingerprint, admitted, expires, remaining, result, generation) CROSS JOIN ONLY {schema}.control c
            """);
        if (count == 1)
        {
            insert.Parameters.AddWithValue(ids[0]);
            insert.Parameters.AddWithValue(fingerprints[0]);
            insert.Parameters.AddWithValue(admitted[0]);
            insert.Parameters.AddWithValue(expires[0]);
            insert.Parameters.AddWithValue(NpgsqlDbType.Integer, (object?)offsets[0] ?? DBNull.Value);
            insert.Parameters.AddWithValue(Sent(outcomes[0], reportProgress));
            insert.Parameters.AddWithValue(generations[0]);
        }
        else
        {
            insert.Parameters.AddWithValue(ids);
            insert.Parameters.AddWithValue(fingerprints);
            insert.Parameters.AddWithValue(admitted);
            insert.Parameters.AddWithValue(expires);
            insert.Parameters.AddWithValue(offsets);
            insert.Parameters.AddWithValue(Sent(outcomes, reportProgress));
            insert.Parameters.AddWithValue(generations);
        }

        batch.BatchCommands.Add(insert);
        return ids;
    }

    private void InsertJournal(NpgsqlBatch batch, string[] ids,
        ReadOnlySpan<LatticePersistenceDecision> group, Action? reportProgress, CancellationToken token)
    {
        var operations = new List<string>(group.Length);
        var ordinals = new List<long>(group.Length);
        var lengths = new List<long>(group.Length);
        var fragments = new List<ReadOnlyMemory<byte>>(group.Length);
        for (var index = 0; index < group.Length; index++)
        {
            if (group[index].Effects is not { } effects)
            {
                continue;
            }

            long ordinal = 0;
            foreach (var segment in effects)
            {
                for (var offset = 0; offset < segment.Length;)
                {
                    var part = segment.Slice(offset, Math.Min(FragmentBytes, segment.Length - offset));
                    Add(part);
                    offset += part.Length;
                }
            }

            // Even a successful no-op occupies one journal position and row.
            if (effects.IsEmpty)
            {
                Add(ReadOnlyMemory<byte>.Empty);
            }

            void Add(ReadOnlyMemory<byte> part)
            {
                token.ThrowIfCancellationRequested();
                if (fragments.Count == RowsPerStatement)
                {
                    Insert();
                    operations = [];
                    ordinals = [];
                    lengths = [];
                    fragments = [];
                }

                operations.Add(ids[index]);
                ordinals.Add(ordinal++);
                lengths.Add(effects.Length);
                fragments.Add(part);
            }
        }

        if (fragments.Count > 0)
        {
            Insert();
        }

        void Insert()
        {
            var insert = Checked("journal", fragments.Count, $"""
                INSERT INTO {schema}.journal
                SELECT r.sequence, f.ordinal, r.operation_id, f.length, f.payload
                FROM unnest($1::text[], $2::bigint[], $3::bigint[], $4::bytea[]) AS f(id, ordinal, length, payload)
                JOIN ONLY {schema}.receipts r ON r.operation_id = f.id WHERE r.sequence IS NOT NULL
                """);
            insert.Parameters.AddWithValue(operations);
            insert.Parameters.AddWithValue(ordinals);
            insert.Parameters.AddWithValue(lengths);
            insert.Parameters.AddWithValue(Sent(fragments, reportProgress));
            batch.BatchCommands.Add(insert);
        }
    }

    // SQL has no statement that raises an error, so a failed integer cast does: it
    // aborts the transaction when a statement changed another number of rows.
    private static NpgsqlBatchCommand Checked(string table, int expected, string change) => new($"""
        WITH changed AS ({change} RETURNING 1)
        SELECT 0 FROM changed
        HAVING CASE count(*) WHEN {expected} THEN false
            ELSE ('{table} changed ' || count(*) || ' rows instead of {expected}')::integer = 0 END
        """);

    // Whether the error is the failed cast by which a statement says that its check failed (Checked, Leader). Any other error
    // of the statement, as of a full disk, says nothing of what it checks.
    private static bool FailedCheck(PostgresException error, NpgsqlBatchCommand check) =>
        ReferenceEquals(error.BatchCommand, check) && error.SqlState == PostgresErrorCodes.InvalidTextRepresentation;

    // Sends a batch, whose first command is BEGIN. With reportProgress each statement ends with an error barrier, so that
    // the server answers it once it completed. After a statement that failed the others fail as an aborted transaction,
    // which the caller ends (StoreConnection.RolledBackAsync).
    private ValueTask SendAsync(StoreConnection target, NpgsqlBatch batch, Action? reportProgress, CancellationToken token)
    {
        if (reportProgress is not null)
        {
            // BEGIN has no barrier of its own: when it fails, the server skips the statement after it. Nor has the COMMIT,
            // behind which the batch ends with one: Npgsql would name the COMMIT for an error that follows its answer
            // (StoreConnection.RolledBackAsync). Behind each barrier the guard stands first.
            batch.EnableErrorBarriers = true;
            batch.BatchCommands[0].AppendErrorBarrier = false;
            batch.BatchCommands[^1].AppendErrorBarrier = false;
            for (var statement = 2; statement < batch.BatchCommands.Count; statement += 2)
            {
                batch.BatchCommands.Insert(statement, Guard());
            }
        }

        return target.ExecuteAsync(batch, reportProgress, token);
    }

    // Without it a statement behind a barrier would commit alone when BEGIN had failed: PostgreSQL refuses LOCK TABLE
    // outside a transaction block, and the server then skips the statement up to its barrier. It has to be the first
    // statement behind the barrier: PostgreSQL 18 takes a later one of a pipeline as inside a block, 14 does not. The
    // lock is the one that the check of the leadership already holds on the table.
    private NpgsqlBatchCommand Guard() =>
        new($"LOCK TABLE ONLY {schema}.leadership IN ROW SHARE MODE") { AppendErrorBarrier = false };

    // The payload of a large group or save goes as streams that report progress as they are sent, also once the store
    // has refused a statement before them.
    private static object Sent(ReadOnlyMemory<byte> value, Action? reportProgress) =>
        reportProgress is null ? value : new ProgressStream(value, reportProgress);

    private static object Sent(IReadOnlyList<ReadOnlyMemory<byte>> values, Action? reportProgress)
    {
        if (reportProgress is null)
        {
            return values;
        }

        var streams = new Stream[values.Count];
        for (var index = 0; index < streams.Length; index++)
        {
            streams[index] = new ProgressStream(values[index], reportProgress);
        }

        return streams;
    }

    private static LatticeException Unavailable(string message, Exception? error = null) =>
        new(LatticeErrorEnum.Unavailable, message, error);

    private static LatticeException LeadershipLost(Exception? error = null) =>
        new(LatticeErrorEnum.LeadershipLost, "This session no longer leads the PostgreSQL store.", error);

    // One statement, so one transaction: the shared leadership lock is taken before any receipt goes, and a
    // superseded leader removes none. The receipts are found by the index on their generation and deleted by
    // their place in the table.
    public async ValueTask<int> RemoveReceiptsAsync(long throughGeneration, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var remove = new NpgsqlCommand($"""
            WITH leader AS (SELECT FROM ONLY {schema}.leadership WHERE number = $1 FOR SHARE),
            removed AS (
                DELETE FROM ONLY {schema}.receipts
                WHERE EXISTS (SELECT FROM leader) AND ctid = ANY(ARRAY(
                    SELECT ctid FROM ONLY {schema}.receipts WHERE generation <= $2 LIMIT $3))
                RETURNING 1)
            SELECT (SELECT count(*) FROM removed) FROM leader
            """);
        remove.Parameters.AddWithValue(leadershipNumber);
        remove.Parameters.AddWithValue(throughGeneration);
        remove.Parameters.AddWithValue((long)limit);
        var taken = Take(cancellationToken) ?? throw LeadershipLost();
        try
        {
            // In doubt, it is made again and removes the same receipts or none.
            return await taken.ChangeAsync(remove, cancellationToken).ConfigureAwait(false) is long removed
                ? (int)removed
                : throw LeadershipLost();
        }
        catch (PostgresException error)
        {
            throw Unavailable("PostgreSQL refused the removal of receipts.", error);
        }
        finally
        {
            GiveBack(taken, cancellationToken);
        }
    }

    // A connection that answers holds the advisory lock, which lasts as long as its backend. A new one becomes the session's
    // own only once the store is taken back over it: over the connection of the session no commit sent before is in doubt, and
    // a synchronous standby holds every receipt read.
    public async ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken)
    {
        if (Take(cancellationToken) is { } taken)
        {
            try
            {
                var held = await ReadHeldAsync(taken, cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    return Holds(held);
                }
            }
            catch (PostgresException error) when (error.InvariantSeverity == "ERROR")
            {
                throw Unavailable("Could not read the PostgreSQL leadership.", error);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // A new one follows.
                taken.LetGo();
            }
            finally
            {
                GiveBack(taken, cancellationToken);
            }
        }

        StoreConnection fresh;
        try
        {
            fresh = await StoreConnection.ConnectAsync(connectionString, "", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not connect to the PostgreSQL store to take its leadership back.", error);
        }

        try
        {
            if (await TakeBackAsync(fresh, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            // The next open finds the store free, as after a close.
            await fresh.UnlockAsync(cancellationToken).ConfigureAwait(false);
            fresh.LetGo();
            return false;
        }
        catch (Exception error)
        {
            // Also one that got the lock and was given up meanwhile. Its process is noted, so that the next question can end it.
            lock (_gate)
            {
                LetGo(fresh);
            }

            if (error is LatticeException)
            {
                throw;
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not take the PostgreSQL leadership back.", error);
        }
    }

    // Over a new connection: the lock, which means that the server process of every earlier connection has ended, so that no
    // transaction sent on one can still commit; the number; a commit that changes nothing; and only then what the store
    // holds. A server counts only once it has confirmed that commit, also when it says that the store lost something: an old
    // primary beside the promoted standby can be behind it. True when the session leads, false when its store is lost,
    // IndeterminateOutcome when the commit is not confirmed or somebody else holds a store that still carries this session's
    // number, and Unavailable for any other holder.
    private async ValueTask<bool> TakeBackAsync(StoreConnection fresh, CancellationToken token)
    {
        var acquired = await TryLockAsync(fresh, token).ConfigureAwait(false);

        // A statement of its own, whose snapshot follows the lock: an advance by another master
        // committed before it and is read here, or waits for the lock this connection now holds.
        var held = await ReadHeldAsync(fresh, token).ConfigureAwait(false);
        if (IsOfAnotherMaster(held.Number))
        {
            return false;
        }

        if (!acquired)
        {
            // A process of this session frees the store once it has ended. With an earlier count another master leads a store
            // that was set back.
            if (await EndOwnProcessesAsync(fresh, token).ConfigureAwait(false) || held.Number != leadershipNumber)
            {
                throw Unavailable("Another session still holds the leadership of the PostgreSQL store.");
            }

            // The holder may have been a process of this session that ended by itself meanwhile: PostgreSQL frees the locks of a
            // process before pg_stat_activity loses it, so the store is free now.
            if (!await TryLockAsync(fresh, token).ConfigureAwait(false))
            {
                throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome,
                    "Another session holds the PostgreSQL store, which nobody has taken from this master. It may be an instance that is " +
                    "opening the store and waits for a synchronous standby, or an earlier connection of this master that the server keeps.");
            }

            held = await ReadHeldAsync(fresh, token).ConfigureAwait(false);
            if (IsOfAnotherMaster(held.Number))
            {
                return false;
            }
        }

        if (!await CommitNothingAsync(fresh, held.Number, token).ConfigureAwait(false))
        {
            return false;
        }

        // Only now does it count what the server holds.
        return GoOnOver(fresh, held, token);
    }

    // Whether the connection has the lock of the store now. Its process is noted before the question goes: the server can give
    // the lock while the answer is lost.
    private async ValueTask<bool> TryLockAsync(StoreConnection fresh, CancellationToken token)
    {
        var acquire = new NpgsqlCommand(
            $"SELECT pg_try_advisory_lock({LockNamespace}, to_regnamespace($1)::oid::integer)");
        acquire.Parameters.AddWithValue(schema);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            _processes.Add(fresh.Process);
        }

        if (await fresh.ReadScalarAsync(acquire, token).ConfigureAwait(false) is true)
        {
            return true;
        }

        lock (_gate)
        {
            _processes.Remove(fresh.Process);
        }

        return false;
    }

    // Another number whose high half, the count of the opens, is not an earlier one. The low half is random and orders
    // nothing. With an earlier count the server lacks the open of this session.
    private bool IsOfAnotherMaster(long number) => number != leadershipNumber && number >> 32 >= leadershipNumber >> 32;

    // A server process that waits for a synchronous standby does not notice that its client is gone, and keeps the lock. It
    // is ended here, and no other: the process of another master that is opening has another start time, whatever its ID. While
    // a commit is in doubt, one that neither waits so nor is idle may still receive it or carry it out, and is left alone until
    // the next question (docs/design/milestone-1-engine-contract.md, "How the provider takes the leadership back"). With
    // track_activities off none shows as idle, and the keepalives end it. True when there was one, ended or not.
    private async ValueTask<bool> EndOwnProcessesAsync(StoreConnection fresh, CancellationToken token)
    {
        (int Id, DateTime? Started)[] own;
        bool inDoubt;
        lock (_gate)
        {
            own = [.. _processes];
            inDoubt = _sent is not null;
        }

        var end = new NpgsqlCommand("""
            SELECT bool_or(CASE WHEN $3 AND a.state <> 'idle' AND a.wait_event IS DISTINCT FROM 'SyncRep' THEN true
                ELSE pg_terminate_backend(a.pid) END)
            FROM pg_stat_activity a
            JOIN unnest($1::integer[], $2::timestamptz[]) AS own(id, started) ON a.pid = own.id AND a.backend_start = own.started
            """);
        end.Parameters.AddWithValue(own.Select(process => process.Id).ToArray());
        end.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, own.Select(process => process.Started).ToArray());
        end.Parameters.AddWithValue(inDoubt);
        try
        {
            return await fresh.ReadScalarAsync(end, token).ConfigureAwait(false) is true;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            // The role of this connection may see the process and not end it.
            return false;
        }
    }

    // Lies in the log of PostgreSQL behind everything this session sent, so a synchronous standby that confirms it holds all
    // of that too. It runs with nothing in doubt as well: an old primary beside the promoted standby can have equal counters
    // and other writes. It changes no value, so it harms no store that turns out to have lost something. False when another
    // master has advanced the number since it was read.
    private async ValueTask<bool> CommitNothingAsync(StoreConnection fresh, long number, CancellationToken token)
    {
        var nothing = new NpgsqlCommand($"""
            UPDATE ONLY {schema}.control SET commits = commits
            WHERE (SELECT number FROM ONLY {schema}.leadership FOR SHARE) = $1 RETURNING commits
            """);
        nothing.Parameters.AddWithValue(number);
        try
        {
            return await fresh.ChangeAsync(nothing, token).ConfigureAwait(false) is not null;
        }
        catch (PostgresException error)
        {
            // Refused, as on a full disk: what the session sent before stays unconfirmed.
            throw StoreConnection.Unconfirmed(error);
        }
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken)
    {
        // None when it was lost or a call let it go, and none while a commit that was given up still has it, for which the close
        // does not wait.
        StoreConnection? leading;
        Task ending;
        lock (_gate)
        {
            leading = _connection;
            _connection = null;
            if (leading is { IsOpen: false })
            {
                LetGo(leading);
                leading = null;
            }

            ending = leading is null ? _ending : Task.CompletedTask;
        }

        try
        {
            // On a normal close confirm release before a replacement can try to open. The connection of a question that the
            // close cut holds the store until the driver has ended it.
            cancellationToken.ThrowIfCancellationRequested();
            await ending.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (leading is not null)
            {
                await leading.UnlockAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Not only an NpgsqlException: a call on a connection that ended since the check above throws InvalidOperationException.
            cancellationToken.ThrowIfCancellationRequested();
            throw new LatticeException(LatticeErrorEnum.Unavailable, "Could not release PostgreSQL leadership.", error);
        }
        finally
        {
            // Idle it ends at once, which frees the store also when the token has fired. When the token cut the release it ends
            // behind the close, which can take as long as the network stays silent.
            await _closing.CancelAsync().ConfigureAwait(false);
            if (leading is { IsLetGo: false })
            {
                await leading.DisposeAsync().ConfigureAwait(false);
            }

            await _extending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await EndMaintenanceAsync(cancellationToken).ConfigureAwait(false);
            _closing.Dispose();
        }
    }
}
