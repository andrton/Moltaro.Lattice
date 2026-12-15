using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace Moltaro.Lattice.PostgreSql;

// One dedicated connection owns the store's advisory lock. The number binds the session to
// this acquisition (docs/design/operation-retry-protocol.md). The engine serializes use and
// closes once. A group is one transaction sent with its COMMIT in one round trip: every check
// raises an error inside it, and PostgreSQL skips the COMMIT after an error in the pipeline.
//
// A failure is sorted into the three kinds of ILatticePersistenceSession. An error PostgreSQL
// reports for a statement (severity ERROR) rolled the transaction back: the session ends it and
// keeps its connection, and with it the leadership, unless the error came from the check of the
// leadership number. A connection known to be ended sends nothing and has lost the leadership.
// Every other failure leaves the outcome unknown: the connection is discarded, which rolls back a
// transaction that did not reach its COMMIT. ConfirmLeadershipAsync connects again and takes the
// advisory lock back while the number is still the session's own (docs/design/milestone-1-engine-contract.md,
// "One store has one master").
internal sealed partial class PostgreSqlSession(
    NpgsqlConnection connection, string connectionString, string schema, byte[] catalog, long leadershipNumber,
    LatticePersistenceHead head, HashSet<ulong> partitions) : ILatticePersistenceSession
{
    // The first key of the advisory lock of a store: "LATT". The second is the OID of its schema.
    internal const int LockNamespace = 0x4C415454;

    // The engine groups up to 32 operations. One statement handles that ordinary
    // group and at most 2 MiB of journal payload, well below PostgreSQL's array
    // limit. Additional statements still belong to the same transaction.
    private const int RowsPerStatement = 32;
    private const int FragmentBytes = 64 * 1024;
    private const int GroupBytes = RowsPerStatement * FragmentBytes;

    public ReadOnlyMemory<byte> Catalog { get; } = catalog;
    public LatticePersistenceHead HeadAtOpen { get; } = head;

    public async ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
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

        // The shared lock of the leadership row precedes the control row and lasts through COMMIT.
        // A missing, duplicate or superseded leader cannot authorize the transition.
        batch.BatchCommands.Add(Leader());
        var control = Checked("control", 1, $"""
            UPDATE ONLY {schema}.control
            SET sequence = sequence + $1, last_root_id = $2, admission_state = $3
            WHERE sequence = $4 AND last_root_id <= $2 AND ($1 <> 0 OR last_root_id = $2)
            """);
        control.Parameters.AddWithValue(successes);
        control.Parameters.AddWithValue(lastRootId);
        control.Parameters.AddWithValue(admissionState);
        control.Parameters.AddWithValue((decimal)expectedSequence);
        batch.BatchCommands.Add(control);

        var remaining = successes;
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
            var ids = InsertReceipts(batch, group, ref remaining);
            InsertJournal(batch, ids, group, cancellationToken);
            decisions = decisions[count..];
        }

        batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
        await ExecuteAsync(batch, cancellationToken).ConfigureAwait(false);
        var committed = expectedSequence + (uint)successes;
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

    // A success takes its position from the new high-water mark of the control row,
    // in the engine's order. A duplicate ID violates the primary key and fails the group.
    private string[] InsertReceipts(NpgsqlBatch batch, ReadOnlySpan<LatticePersistenceDecision> group, ref int remaining)
    {
        var count = group.Length;
        var ids = new string[count];
        var fingerprints = new ReadOnlyMemory<byte>[count];
        var admitted = new long[count];
        var expires = new long[count];
        var offsets = new int?[count];
        var outcomes = new ReadOnlyMemory<byte>[count];
        for (var index = 0; index < count; index++)
        {
            var decision = group[index];
            ids[index] = decision.Admission.OperationId.ToString();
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
            ? "(VALUES ($1::text, $2::bytea, $3::bigint, $4::bigint, $5::integer, $6::bytea))"
            : "unnest($1::text[], $2::bytea[], $3::bigint[], $4::bigint[], $5::integer[], $6::bytea[])";
        var insert = Checked("receipts", count, $"""
            INSERT INTO {schema}.receipts (operation_id, fingerprint, admitted_at, expires_at, sequence, outcome)
            SELECT d.id, d.fingerprint, d.admitted, d.expires, c.sequence - d.remaining, d.result
            FROM {source} AS d(id, fingerprint, admitted, expires, remaining, result) CROSS JOIN ONLY {schema}.control c
            """);
        if (count == 1)
        {
            insert.Parameters.AddWithValue(ids[0]);
            insert.Parameters.AddWithValue(fingerprints[0]);
            insert.Parameters.AddWithValue(admitted[0]);
            insert.Parameters.AddWithValue(expires[0]);
            insert.Parameters.AddWithValue(NpgsqlDbType.Integer, (object?)offsets[0] ?? DBNull.Value);
            insert.Parameters.AddWithValue(outcomes[0]);
        }
        else
        {
            insert.Parameters.AddWithValue(ids);
            insert.Parameters.AddWithValue(fingerprints);
            insert.Parameters.AddWithValue(admitted);
            insert.Parameters.AddWithValue(expires);
            insert.Parameters.AddWithValue(offsets);
            insert.Parameters.AddWithValue(outcomes);
        }

        batch.BatchCommands.Add(insert);
        return ids;
    }

    private void InsertJournal(NpgsqlBatch batch, string[] ids,
        ReadOnlySpan<LatticePersistenceDecision> group, CancellationToken token)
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
            insert.Parameters.AddWithValue(fragments);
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

    private async ValueTask ExecuteAsync(NpgsqlBatch batch, CancellationToken token)
    {
        try
        {
            await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.InvariantSeverity == "ERROR")
        {
            // The error left the transaction aborted and skipped its COMMIT. Ending it keeps the
            // connection; if that fails, discarding the connection rolls it back as well.
            try
            {
                await using var rollback = new NpgsqlCommand("ROLLBACK", connection);
                await rollback.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            if (Superseded(error))
            {
                throw LeadershipLost(error);
            }

            throw Unavailable("PostgreSQL rolled back the group.", error);
        }
        catch (Exception error)
        {
            // Discarding the dedicated connection rolls back a transaction that did not reach its
            // COMMIT; one that did may have committed, even if the driver observed cancellation.
            await connection.DisposeAsync().ConfigureAwait(false);
            throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome,
                "The PostgreSQL commit was not confirmed.", error);
        }
    }

    // The check of the leadership number (Leader) raised its error: another master advanced the number. Npgsql
    // names no command of a batch in the error, so the check is known by the text it fails to cast, which
    // PostgreSQL quotes in the message in every language.
    private const string Superseding = "another master leads this store";

    private static bool Superseded(PostgresException error) =>
        error.SqlState == PostgresErrorCodes.InvalidTextRepresentation && error.MessageText.Contains(Superseding, StringComparison.Ordinal);

    private static LatticeException Unavailable(string message, Exception? error = null) =>
        new(LatticeErrorEnum.Unavailable, message, error);

    private static LatticeException LeadershipLost(Exception? error = null) =>
        new(LatticeErrorEnum.LeadershipLost, "This session no longer leads the PostgreSQL store.", error);

    // Under the engine's use of the session, as a commit. A connection that answers holds the advisory lock,
    // since the lock lasts as long as its backend. A new connection takes the lock back only while the number
    // is still the session's own; taking it means that the backend of every earlier connection has ended, so
    // no transaction sent on one can still commit.
    public async ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.FullState == ConnectionState.Open)
        {
            try
            {
                return await NumberAsync(connection, cancellationToken).ConfigureAwait(false) == leadershipNumber;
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
            fresh = await ConnectAsync("SET search_path = pg_catalog; SET synchronous_commit = on", cancellationToken)
                .ConfigureAwait(false);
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
            var acquired = await acquire.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;

            // A statement of its own, whose snapshot follows the lock: an advance by another master
            // committed before it and is read here, or waits for the lock this connection now holds.
            var own = await NumberAsync(fresh, cancellationToken).ConfigureAwait(false) == leadershipNumber;
            if (acquired && own)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                connection = fresh;
                return true;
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

    private async ValueTask<long> NumberAsync(NpgsqlConnection target, CancellationToken cancellationToken)
    {
        await using var read = new NpgsqlCommand($"SELECT (SELECT number FROM ONLY {schema}.leadership)", target);
        return await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long? ?? 0;
    }

    // A connection of this session with the settings every statement of it assumes. Npgsql can wait for an
    // encryption negotiation reply until its own connection timeout and refuses Close while connecting: a
    // connection whose negotiation is cut short is disposed once the negotiation ends.
    private async ValueTask<NpgsqlConnection> ConnectAsync(string settings, CancellationToken cancellationToken)
    {
        var opened = new NpgsqlConnection(connectionString);
        Task? negotiation = null;
        try
        {
            negotiation = opened.OpenAsync(cancellationToken);
            await negotiation.WaitAsync(cancellationToken).ConfigureAwait(false);
            negotiation = null;
            await using var setup = new NpgsqlCommand(settings, opened);
            await setup.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return opened;
        }
        catch
        {
            if (negotiation is null)
            {
                await opened.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _ = LatticePostgreSqlProvider.DisposeAfterNegotiationAsync(negotiation, opened);
            }

            throw;
        }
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

            await using var release = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock_all()", connection);
            await release.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException error)
        {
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
