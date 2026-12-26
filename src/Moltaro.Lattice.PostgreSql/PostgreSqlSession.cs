using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace Moltaro.Lattice.PostgreSql;

// One dedicated connection owns the store's advisory lock, and the leadership number binds the session to
// this acquisition. The engine serializes use and closes once. A group is one transaction sent with its
// COMMIT in one round trip (docs/design/operation-retry-protocol.md#one-durable-transition), and a failure
// is sorted into the kinds of ILatticePersistenceSession as docs/design/milestone-1-engine-contract.md, "How
// a failure of the store ends", says.
internal sealed partial class PostgreSqlSession(
    NpgsqlConnection connection, string connectionString, string schema, byte[] catalog, long leadershipNumber,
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

    // The counters of the control row as this session last saw them committed: the sequence, the last root ID and
    // the number of commits, which every commit advances, also one that changes only the admission state. Used, as
    // the connection, only under the engine's use of the session.
    private (ulong Sequence, long LastRootId, long Commits) _stored = (head.Sequence, head.LastRootId, commits);

    // The counters the control row holds if the commit whose outcome is unknown committed; null when no
    // outcome is unknown.
    private (ulong Sequence, long LastRootId, long Commits)? _sent;

    // Set by the first commit, with which the engine ends its open; read by a read of the journal (ReadJournalAsync).
    private volatile bool _committedOnce;

    public ReadOnlyMemory<byte> Catalog { get; } = catalog;
    public LatticePersistenceHead HeadAtOpen { get; } = head;

    public async ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        Action reportProgress,
        CancellationToken cancellationToken)
    {
        var successes = Validate(decisions.Span);
        cancellationToken.ThrowIfCancellationRequested();
        if (ulong.MaxValue - expectedSequence < (uint)successes)
        {
            throw Unavailable("The journal sequence is exhausted.");
        }

        if (connection.FullState != ConnectionState.Open)
        {
            throw LeadershipLost();
        }

        await using var batch = new NpgsqlBatch(connection);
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
        control.Parameters.AddWithValue(_stored.Commits);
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
        var target = (committed, lastRootId, _stored.Commits + 1);
        await ExecuteAsync(batch, control, target, largeProgress, cancellationToken).ConfigureAwait(false);
        Confirmed(target);
        _committedOnce = true;
        AfterCommit(committed);
        return committed;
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
        SELECT CASE count(*) WHEN {expected} THEN 0
            ELSE ('{table} changed ' || count(*) || ' rows instead of {expected}')::integer END
        FROM changed
        """);

    // Sends a group, reporting its progress when it is large (SendAsync); target is what the control row holds once it
    // committed.
    private async ValueTask ExecuteAsync(NpgsqlBatch batch, NpgsqlBatchCommand control,
        (ulong Sequence, long LastRootId, long Commits) target, Action? reportProgress, CancellationToken token)
    {
        try
        {
            await SendAsync(batch, reportProgress, token).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            if (await RolledBackAsync(batch, failure, token).ConfigureAwait(false) is not { } error)
            {
                _sent = target;
                throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome,
                    "The PostgreSQL commit was not confirmed.", failure);
            }

            if (FailedCheck(error, control) && !await StillLeadsAsync(token).ConfigureAwait(false))
            {
                throw LeadershipLost(error);
            }

            throw Unavailable("PostgreSQL rolled back the group.", error);
        }
    }

    // Whether the error is the failed cast by which a statement says that its check failed (Checked, Leader). Any other error
    // of the statement, as of a full disk, says nothing of what it checks.
    private static bool FailedCheck(PostgresException error, NpgsqlBatchCommand check) =>
        ReferenceEquals(error.BatchCommand, check) && error.SqlState == PostgresErrorCodes.InvalidTextRepresentation;

    // Ends the transaction of a batch that failed and returns the error by which PostgreSQL rolled it back, or null when it
    // may have committed: the three kinds of error in docs/design/milestone-1-engine-contract.md, How a failure of the store
    // ends. The error is thrown alone or, behind error barriers, as the first of those Npgsql gathers from the statements
    // after it. A connection that did not end the transaction is discarded, and PostgreSQL then rolls back what has not
    // reached its COMMIT; the next call that needs the connection finds it ended.
    private static async ValueTask<PostgresException?> RolledBackAsync(NpgsqlBatch batch, Exception failure, CancellationToken token)
    {
        var used = batch.Connection!;
        var first = failure is NpgsqlException { InnerException: AggregateException { InnerExceptions: [var cause, ..] } } ? cause : failure;
        var error = first as PostgresException;
        if (error is not { InvariantSeverity: "ERROR", BatchCommand: { } failed })
        {
            await used.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        try
        {
            await using var rollback = new NpgsqlCommand("ROLLBACK", used);
            await rollback.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            return error;
        }
        catch (Exception)
        {
            await used.DisposeAsync().ConfigureAwait(false);
            return ReferenceEquals(failed, batch.BatchCommands[^1]) ? null : error;
        }
    }

    // After the check of the control row failed, which checks the leadership number as well: true when the number
    // is still the session's own and the store holds what this session last committed, so that the check refused
    // the request itself. Otherwise another master advanced the number, or the store changed under the session,
    // as a failover to a standby that lacks a commit does. Numbers only grow and nothing else changes the control
    // row, so a read after the failure tells which. A read that fails ends the connection, and one on a connection
    // that has ended tells nothing: the leadership is lost then.
    private async ValueTask<bool> StillLeadsAsync(CancellationToken token)
    {
        try
        {
            var held = await ReadHeldAsync(connection, token).ConfigureAwait(false);
            return held.Number == leadershipNumber && (held.Sequence, held.LastRootId, held.Commits) == _stored;
        }
        catch (Exception)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            return false;
        }
    }

    // Sends a batch, whose first command is BEGIN, in one round trip. With reportProgress each statement ends with an
    // error barrier, so that the server answers it once it completed; the reader stops at each statement that returns
    // rows, as every statement that carries data does, and reports progress. After a statement that failed the others
    // fail as an aborted transaction, which the caller ends (RolledBackAsync). Npgsql reads those failures without a word to
    // the caller and cannot stop sending; the streams of the payload go on reporting meanwhile (Sent).
    private async ValueTask SendAsync(NpgsqlBatch batch, Action? reportProgress, CancellationToken token)
    {
        if (reportProgress is null)
        {
            await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            return;
        }

        // BEGIN has no barrier of its own: when it fails, the server skips the statement after it. Nor has the COMMIT,
        // behind which the batch ends with one: Npgsql would name the COMMIT for an error that follows its answer
        // (RolledBackAsync). Behind each barrier the guard stands first.
        batch.EnableErrorBarriers = true;
        batch.BatchCommands[0].AppendErrorBarrier = false;
        batch.BatchCommands[^1].AppendErrorBarrier = false;
        for (var statement = 2; statement < batch.BatchCommands.Count; statement += 2)
        {
            batch.BatchCommands.Insert(statement, Guard());
        }

        // The registration of Npgsql on the token ends once it has read an error, although it reads on after it.
        await using var ending = token.Register(batch.Cancel);
        await using var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false);
        do
        {
            reportProgress();
        }
        while (await reader.NextResultAsync(token).ConfigureAwait(false));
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
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.FullState != ConnectionState.Open)
        {
            throw LeadershipLost();
        }

        await using var remove = new NpgsqlCommand($"""
            WITH leader AS (SELECT FROM ONLY {schema}.leadership WHERE number = $1 FOR SHARE),
            removed AS (
                DELETE FROM ONLY {schema}.receipts
                WHERE EXISTS (SELECT FROM leader) AND ctid = ANY(ARRAY(
                    SELECT ctid FROM ONLY {schema}.receipts WHERE generation <= $2 LIMIT $3))
                RETURNING 1)
            SELECT (SELECT count(*) FROM leader), (SELECT count(*) FROM removed)
            """, connection);
        remove.Parameters.AddWithValue(leadershipNumber);
        remove.Parameters.AddWithValue(throughGeneration);
        remove.Parameters.AddWithValue((long)limit);
        try
        {
            var (leaders, removed) = await remove.ReadAnswerAsync(async reader =>
            {
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                return (reader.GetInt64(0), reader.GetInt64(1));
            }, cancellationToken).ConfigureAwait(false);
            return leaders == 0 ? throw LeadershipLost() : (int)removed;
        }
        catch (PostgresException error) when (error.InvariantSeverity == "ERROR")
        {
            throw Unavailable("PostgreSQL refused the removal of receipts.", error);
        }
        catch (Exception error) when (error is not LatticeException)
        {
            // The statement may have committed; removing again removes the same receipts or none.
            await connection.DisposeAsync().ConfigureAwait(false);
            throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The removal of receipts was not confirmed.", error);
        }
    }

    // Under the engine's use of the session, as a commit. A connection that answers holds the advisory lock,
    // since the lock lasts as long as its backend. A new connection takes the lock back only while the number
    // is still the session's own; taking it means that the backend of every earlier connection has ended, so
    // no transaction sent on one can still commit. Either way the session leads only a store that holds what
    // it committed (Holds).
    public async ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.FullState == ConnectionState.Open)
        {
            try
            {
                return Holds(await ReadHeldAsync(connection, cancellationToken).ConfigureAwait(false));
            }
            catch (PostgresException error) when (error.InvariantSeverity == "ERROR")
            {
                throw Unavailable("Could not read the PostgreSQL leadership.", error);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The connection has ended; a new one follows.
            }
        }

        NpgsqlConnection fresh;
        try
        {
            fresh = await ConnectAsync(connectionString, "", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not connect to the PostgreSQL store to take its leadership back.", error);
        }

        try
        {
            await using var acquire = new NpgsqlCommand(
                $"SELECT pg_try_advisory_lock({LockNamespace}, to_regnamespace($1)::oid::integer)", fresh);
            acquire.Parameters.AddWithValue(schema);
            var acquired = await acquire.ReadScalarAsync(cancellationToken).ConfigureAwait(false) is true;

            // A statement of its own, whose snapshot follows the lock: an advance by another master
            // committed before it and is read here, or waits for the lock this connection now holds.
            var held = await ReadHeldAsync(fresh, cancellationToken).ConfigureAwait(false);
            var own = held.Number == leadershipNumber;
            if (acquired && own)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                connection = fresh;
                return Holds(held);
            }

            await fresh.DisposeAsync().ConfigureAwait(false);
            if (own)
            {
                // The backend of the earlier connection has not ended yet, or another master is opening.
                throw Unavailable("Another session still holds the leadership of the PostgreSQL store.");
            }

            return false;
        }
        catch (Exception error) when (error is not LatticeException)
        {
            await fresh.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not take the PostgreSQL leadership back.", error);
        }
    }

    // Whether the session leads the store it committed to: its number, the counters of the last commit it
    // saw confirmed or of the one whose outcome it does not know, which the engine then settles by its
    // operation ID, and every transaction of the base it saw confirmed. Otherwise the store lost something the
    // session saw confirmed, as after a failover to a standby that had not received it: the session can never
    // lead that store again. The count of commits finds a lost commit that changed neither the sequence nor the
    // last root ID, such as one of refusals or of the admission state alone.
    private bool Holds((long Number, ulong Sequence, long LastRootId, long Commits, bool Base) held)
    {
        var counters = (held.Sequence, held.LastRootId, held.Commits);
        if (held.Number != leadershipNumber || !held.Base || (counters != _stored && counters != _sent))
        {
            return false;
        }

        Confirmed(counters);
        return true;
    }

    // The control row holds these counters, as a commit or a read of the row confirmed.
    private void Confirmed((ulong Sequence, long LastRootId, long Commits) counters)
    {
        _stored = counters;
        _sent = null;
        Volatile.Write(ref _confirmedCommits, counters.Commits);
    }

    // The leadership number, the counters of the control row, and whether the store holds every transaction of the base
    // this session saw confirmed. A missing row reads as the number 0, which no session holds: such a store is not the one
    // the session led. The base is saved beside this read, so its bound is taken before the statement is sent: a save
    // confirmed after the store answered would otherwise look lost. The store may hold more, whose reply was lost.
    private async ValueTask<(long Number, ulong Sequence, long LastRootId, long Commits, bool Base)> ReadHeldAsync(
        NpgsqlConnection target, CancellationToken cancellationToken)
    {
        await using var read = new NpgsqlCommand($"""
            SELECT (SELECT number FROM ONLY {schema}.leadership), (SELECT sequence FROM ONLY {schema}.control),
                (SELECT last_root_id FROM ONLY {schema}.control), (SELECT commits FROM ONLY {schema}.control),
                (SELECT generation FROM ONLY {schema}.base_position) >= $1
            """, target);
        read.Parameters.AddWithValue(Volatile.Read(ref _confirmedBase));
        return await read.ReadAnswerAsync(async reader =>
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(4))
            {
                return (0L, 0UL, 0L, 0L, false);
            }

            return (reader.GetInt64(0), (ulong)reader.GetDecimal(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetBoolean(4));
        }, cancellationToken).ConfigureAwait(false);
    }

    // A connection whose first command holds the statements of setup, each ended, and SessionSettings, in one round trip;
    // a pinned setting that the connection string contradicts is refused with InvalidConfiguration. Npgsql can wait
    // for an encryption negotiation reply until its own connection timeout and refuses Close while connecting: a
    // connection whose negotiation is cut short has run no SQL and is disposed once the negotiation ends.
    internal static async ValueTask<NpgsqlConnection> ConnectAsync(string connectionString, string setup,
        CancellationToken cancellationToken)
    {
        var opened = new NpgsqlConnection(connectionString);
        Task? negotiation = null;
        try
        {
            negotiation = opened.OpenAsync(cancellationToken);
            await negotiation.WaitAsync(cancellationToken).ConfigureAwait(false);
            negotiation = null;
            await using var command = new NpgsqlCommand($"{setup} {SessionSettings.Apply}", opened);
            var conflict = await command.ReadAnswerAsync(async conflicts => await conflicts.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? SessionSettings.Refusal(conflicts.GetString(0), conflicts.GetString(1), conflicts.GetString(2))
                : null, cancellationToken).ConfigureAwait(false);
            return conflict is null ? opened : throw conflict;
        }
        catch
        {
            if (negotiation is null)
            {
                await opened.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _ = DisposeAfterNegotiationAsync(negotiation, opened);
            }

            throw;
        }
    }

    // Frees the store at once. A dropped connection frees it only when its server process ends, a moment later.
    internal static async Task UnlockAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var release = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock_all()", connection);
        await release.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DisposeAfterNegotiationAsync(Task negotiation, NpgsqlConnection connection)
    {
        await negotiation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await connection.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken)
    {
        try
        {
            // On a normal close confirm release before a replacement can try to open.
            cancellationToken.ThrowIfCancellationRequested();
            if (connection.State != ConnectionState.Open)
            {
                return;
            }

            await UnlockAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Not only an NpgsqlException: a call on a connection that ended since the check above throws InvalidOperationException.
            cancellationToken.ThrowIfCancellationRequested();
            throw new LatticeException(LatticeErrorEnum.Unavailable, "Could not release PostgreSQL leadership.", error);
        }
        finally
        {
            await _closing.CancelAsync().ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
            await _extending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await DropMaintenanceAsync().ConfigureAwait(false);
            _closing.Dispose();
        }
    }
}
