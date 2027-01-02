using System.Data.Common;
using System.Text;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

/// <summary>
/// Selects one Lattice database by its dedicated PostgreSQL schema. Different schemas in
/// the same physical database can have active masters at the same time.
/// </summary>
/// <remarks>
/// The first open creates the schema. Leave it absent until then. An existing schema
/// must contain a complete store, even when the application supplies a Lattice schema.
/// Leadership is held by a direct PostgreSQL session; if it ends, the master takes the
/// leadership again on a new session unless another master took the store. A proxy that
/// pools connections per transaction cannot provide this guarantee. The server must be
/// PostgreSQL 14 or later, built with lz4.
/// <para>
/// A write succeeds once PostgreSQL has confirmed its commit. With a standby named in
/// <c>synchronous_standby_names</c> that is once the standby has it: while none confirms, no
/// write succeeds and no master opens. A server in recovery, as a standby that is not promoted,
/// is refused.
/// </para>
/// <para>
/// If opening is cancelled during connection negotiation, Npgsql may retain the socket
/// until the server replies or the finite driver connection timeout expires. The provider
/// disposes any late connection without issuing store commands or taking leadership.
/// </para>
/// </remarks>
public sealed class LatticePostgreSqlProvider : ILatticePersistenceProvider
{
    // The most leaderships an open gives (LatticePersistenceHead.Leaderships); the store keeps no more.
    private const int MostLeaderships = 1_000;

    private readonly string _connectionString;
    private readonly string _schemaName;
    private readonly string _quotedSchema;

    /// <summary>
    /// Configures the store without connecting. The name is a single identifier,
    /// preserved exactly, including case, whitespace and punctuation.
    /// </summary>
    /// <param name="connectionString">The Npgsql connection string for the physical database.</param>
    /// <param name="schemaName">The dedicated PostgreSQL schema name, without SQL quoting.</param>
    /// <remarks>
    /// Leave <c>Command Timeout</c> out of the connection string. The engine bounds its calls to the
    /// store: an attempt ends once <see cref="LatticeDatabaseOptions.PersistenceAttemptTimeout"/> passes
    /// without progress. A commit or a save of the base of more than 2 MiB makes progress while the
    /// store keeps taking its data or finishes parts of it, and may take longer in all; a smaller one
    /// has to finish within that time.
    /// <para>
    /// The master waits no longer than that for a commit, a lookup of outcomes, a removal of old ones, a
    /// check of its leadership or a call for the base, whatever Npgsql does, over TLS as well. Npgsql can
    /// go on with the call behind it. A commit and a save of the base keep the memory they were sent from
    /// until Npgsql is done: over TLS about 16 minutes on Linux when the network has gone silent, and
    /// possibly until the process ends when the server process has stopped. A close waits for neither. It
    /// releases the leadership within <see cref="LatticeDatabaseOptions.OpenTimeout"/>, or reports that it
    /// could not.
    /// </para>
    /// <para>
    /// An open does not wait for Npgsql either once <see cref="LatticeDatabaseOptions.OpenTimeout"/> has
    /// passed or it was cancelled: its connection ends behind it. Before Npgsql breaks a connection whose
    /// call was ended, it sends a cancel request to the server on a new one. On a network gone silent
    /// that request waits for the connect <c>Timeout</c>, twice when <c>GssEncryptionMode</c> is
    /// <c>Prefer</c>, its default, since Npgsql then tries again without GSS encryption, and a host name
    /// is looked up first. Over TLS the end of the connection can also wait for data that stalled on its
    /// way, as above. Until the server has noticed the end, another open can report that another master
    /// owns the store: try it again, for about half a minute with the default settings.
    /// </para>
    /// <para>
    /// Keep TLS on all the same, since without it nothing protects the data on its way or proves which
    /// server answers.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// An argument is missing or blank, the connection string is malformed, sets an infinite
    /// connection timeout (<c>Timeout=0</c>) or sets <c>Command Timeout</c> to any value, or the schema
    /// name contains a null character, is invalid Unicode, exceeds 63 UTF-8 bytes or uses
    /// a reserved namespace (<c>public</c>, <c>information_schema</c> or a <c>pg_</c> prefix).
    /// </exception>
    public LatticePostgreSqlProvider(string connectionString, string schemaName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);

        // A truncated identifier or a replacement character could select another store.
        if (schemaName.Contains('\0') || new UTF8Encoding(false, true).GetByteCount(schemaName) > 63 ||
            schemaName is "public" or "information_schema" || schemaName.StartsWith("pg_", StringComparison.Ordinal))
        {
            throw new ArgumentException("Supply a dedicated PostgreSQL schema name of at most 63 UTF-8 bytes.", nameof(schemaName));
        }

        _schemaName = schemaName;
        using var builder = new NpgsqlCommandBuilder();
        _quotedSchema = builder.QuoteIdentifier(schemaName);

        // The lock belongs to a physical session. Never lend that session to a pool or
        // an ambient transaction, even if the caller uses both for application queries.
        var settings = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            Multiplexing = false,
            Enlist = false,
            CancellationTimeout = -1,
            ClientEncoding = "UTF8",
            Encoding = "UTF8",

            // The statement an error names tells a rollback from a commit in doubt (StoreConnection.RolledBackAsync).
            // Without it every refusal would be an unknown outcome.
            IncludeFailedBatchedCommand = true,
        };
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.Host, nameof(connectionString));
        if (settings.Timeout == 0)
        {
            throw new ArgumentException("Connection negotiation requires a finite Npgsql Timeout.", nameof(connectionString));
        }

        // Npgsql counts a command timeout from the send of a batch, which gets no byte back before its end: it would end
        // a commit that the store keeps taking. The engine bounds every call through its token instead.
        var given = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (given.ContainsKey("Command Timeout") || given.ContainsKey("CommandTimeout"))
        {
            throw new ArgumentException(
                "Leave Command Timeout out of the connection string: the engine ends each call to the store once " +
                "PersistenceAttemptTimeout passes without progress, which a command timeout could not honor.",
                nameof(connectionString));
        }

        settings.CommandTimeout = 0;
        _connectionString = settings.ConnectionString;
    }

    /// <inheritdoc />
    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StoreConnection? connection = null;
        Exception? refusal = null;
        var inTransaction = false;
        try
        {
            connection = await StoreConnection.ConnectAsync(_connectionString, "", cancellationToken).ConfigureAwait(false);
            var locked = await TryLockAsync(connection, cancellationToken).ConfigureAwait(false);
            if (locked is false)
            {
                throw Occupied();
            }

            byte[]? stored = null;
            if (locked is true)
            {
                stored = await ReadCatalogAsync(connection, cancellationToken).ConfigureAwait(false);
                Check(stored);

                // A server that confirms nothing keeps its number: a later one would end the master that may still run on this store.
                // Without the lock of the store nobody advances the number, so there is none to check.
                var nothing = new NpgsqlCommand($"UPDATE ONLY {_quotedSchema}.control SET commits = commits");
                await connection.ChangeAsync(nothing, cancellationToken).ConfigureAwait(false);
            }
            else if (initialCatalog is null)
            {
                throw new LatticeException(LatticeErrorEnum.InvalidConfiguration,
                    $"Supply a schema to create the PostgreSQL store '{_schemaName}'.");
            }

            var begin = new NpgsqlCommand("BEGIN");
            await connection.ExecuteAsync(begin, cancellationToken).ConfigureAwait(false);
            inTransaction = true;
            var session = stored is null
                ? await CreateAsync(connection, initialCatalog!.Value, leadershipNonce, cancellationToken).ConfigureAwait(false)
                : await LeadAsync(connection, stored, leadershipNonce, cancellationToken).ConfigureAwait(false);
            var commit = new NpgsqlCommand("COMMIT");
            await connection.ChangeAsync(commit, cancellationToken).ConfigureAwait(false);
            inTransaction = false;
            await session.CreateAheadAtOpenAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return session;
        }
        catch (Exception error)
        {
            // The caller gets why the open failed, also when it is cancelled during the release.
            var cancelled = cancellationToken.IsCancellationRequested;
            if (connection is not null)
            {
                await ReleaseAsync(connection, inTransaction, cancellationToken).ConfigureAwait(false);
            }

            // Passes unchanged: what the engine refused, a cancellation, and what already says why the open failed.
            var unconfirmed = error is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome };
            var told = error is OperationCanceledException || (error is LatticeException && !unconfirmed);
            if (told || ReferenceEquals(error, refusal))
            {
                throw;
            }

            // A commit in doubt is a failed open: no write of the application is in question, and the open can be repeated.
            var reason = $"Could not open the PostgreSQL store '{_schemaName}'.";
            var cause = error;
            if (unconfirmed)
            {
                reason += $" {error.Message}";
                cause = error.InnerException;
            }

            throw cancelled
                ? new OperationCanceledException(reason, cause, cancellationToken)
                : new LatticeException(LatticeErrorEnum.Unavailable, reason, cause);
        }

        // What the check throws is the engine's refusal, which reaches the caller unchanged.
        void Check(ReadOnlyMemory<byte> catalog)
        {
            try
            {
                checkCatalog(catalog);
            }
            catch (Exception error)
            {
                refusal = error;
                throw;
            }
        }
    }

    // The store of an open that failed is free when the open returns, as after a close, while the connection still answers.
    // Its transaction ends first: it may hold the row of the leadership. Once the open is cancelled or out of time, the
    // connection ends behind it, which the driver can hold up on a silent path, and the store is free when the server notices.
    private static async Task ReleaseAsync(StoreConnection connection, bool inTransaction, CancellationToken cancellationToken)
    {
        try
        {
            if (connection.IsOpen)
            {
                if (inTransaction)
                {
                    var rollback = new NpgsqlCommand("ROLLBACK");
                    await connection.ExecuteAsync(rollback, cancellationToken).ConfigureAwait(false);
                }

                await connection.UnlockAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The caller gets the failure of the open.
        }

        await connection.DisposeAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // Whether the lock of the store was free and is taken; null when the schema does not exist.
    private async Task<bool?> TryLockAsync(StoreConnection connection, CancellationToken cancellationToken)
    {
        // The first key identifies Lattice ("LATT"). The namespace OID identifies a
        // live schema within this database only. It never becomes a stored identity.
        var acquire = new NpgsqlCommand($"""
            SELECT pg_try_advisory_lock({PostgreSqlSession.LockNamespace}, oid::integer)
            FROM pg_namespace WHERE nspname::text COLLATE "C" = $1
            """);
        acquire.Parameters.AddWithValue(_schemaName);
        return (bool?)await connection.ReadScalarAsync(acquire, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PostgreSqlSession> CreateAsync(StoreConnection connection, ReadOnlyMemory<byte> initialCatalog,
        uint leadershipNonce, CancellationToken cancellationToken)
    {
        // Only a missing namespace is new. PostgreSQL arbitrates two simultaneous
        // creators through the unique name in pg_namespace. Never adopt the winner's schema.
        var create = new NpgsqlCommand($"CREATE SCHEMA {_quotedSchema}");
        try
        {
            await connection.ExecuteAsync(create, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.DuplicateSchema or PostgresErrorCodes.UniqueViolation)
        {
            throw Occupied();
        }

        if (await TryLockAsync(connection, cancellationToken).ConfigureAwait(false) is not true)
        {
            throw Occupied();
        }

        var first = new LatticePersistenceLeadership((1L << 32) | leadershipNonce, StartSequence: 0);
        var tables = new NpgsqlCommand($"""
            CREATE TABLE {_quotedSchema}.catalog (data bytea NOT NULL);
            CREATE TABLE {_quotedSchema}.leadership (number bigint NOT NULL CHECK (number > 0));
            CREATE TABLE {_quotedSchema}.leaderships (
                start_sequence numeric(20,0) PRIMARY KEY CHECK (start_sequence BETWEEN 0 AND 18446744073709551615),
                number bigint NOT NULL CHECK (number > 0));
            CREATE TABLE {_quotedSchema}.control (
                sequence numeric(20,0) NOT NULL CHECK (sequence BETWEEN 0 AND 18446744073709551615),
                last_root_id bigint NOT NULL CHECK (last_root_id >= 0),
                admission_state bytea NOT NULL,
                commits bigint NOT NULL CHECK (commits >= 0));
            CREATE TABLE {_quotedSchema}.receipts (
                operation_id text COLLATE "C" PRIMARY KEY,
                generation bigint NOT NULL,
                fingerprint bytea NOT NULL CHECK (octet_length(fingerprint) = 32),
                admitted_at bigint NOT NULL,
                expires_at bigint NOT NULL,
                sequence numeric(20,0),
                outcome bytea NOT NULL,
                CHECK (sequence IS NULL OR sequence > 0));
            CREATE INDEX ON {_quotedSchema}.receipts (generation);
            CREATE TABLE {_quotedSchema}.journal (
                sequence numeric(20,0) NOT NULL,
                ordinal bigint NOT NULL,
                operation_id text COLLATE "C" NOT NULL,
                length bigint NOT NULL,
                effects bytea NOT NULL,
                PRIMARY KEY (sequence, ordinal)) PARTITION BY RANGE (sequence);
            CREATE TABLE {_quotedSchema}.journal_0 PARTITION OF {_quotedSchema}.journal
                FOR VALUES FROM (0) TO ({PostgreSqlSession.PartitionSpan});
            CREATE TABLE {_quotedSchema}.base (
                type_id integer NOT NULL,
                key bytea NOT NULL,
                root_id bigint NOT NULL,
                data bytea COMPRESSION lz4 NOT NULL,
                PRIMARY KEY (type_id, key)) WITH ({PostgreSqlSession.BaseStorage});
            CREATE INDEX ON {_quotedSchema}.base (root_id);
            CREATE TABLE {_quotedSchema}.base_position (
                sequence numeric(20,0) NOT NULL CHECK (sequence BETWEEN 0 AND 18446744073709551615),
                state bytea NOT NULL,
                generation bigint NOT NULL);
            INSERT INTO {_quotedSchema}.leadership VALUES ({first.Number});
            INSERT INTO {_quotedSchema}.leaderships VALUES ({first.StartSequence}, {first.Number});
            INSERT INTO {_quotedSchema}.control VALUES (0, 0, '', 0);
            INSERT INTO {_quotedSchema}.base_position VALUES (0, '', 0)
            """);
        await connection.ExecuteAsync(tables, cancellationToken).ConfigureAwait(false);
        var install = new NpgsqlCommand($"INSERT INTO {_quotedSchema}.catalog VALUES ($1) RETURNING data");
        install.Parameters.AddWithValue(initialCatalog);
        var catalog = (byte[])(await connection.ReadScalarAsync(install, cancellationToken).ConfigureAwait(false))!;
        var head = new LatticePersistenceHead(0, 0, default, new[] { first });
        return new PostgreSqlSession(connection, _connectionString, _quotedSchema, catalog, first.Number, head, 0, 0, [0]);
    }

    // The stored catalog of a store whose layout is complete.
    private async Task<byte[]> ReadCatalogAsync(StoreConnection connection, CancellationToken cancellationToken)
    {
        // An existing namespace must have the complete persistent layout. In particular,
        // never read a view or trust a table whose contents can disappear after a crash.
        // Only the journal has children: its partitions, each named for its lower bound
        // and bound to its range. A table of that name that is no partition is a partition
        // whose detach ended before its drop; it holds nothing after the base and is dropped
        // by the next move of the base.
        var layout = new NpgsqlCommand("""
            WITH relations AS (
                SELECT c.oid, c.relname::text AS name, c.relkind, c.relpersistence,
                    pg_get_expr(c.relpartbound, c.oid) AS bound,
                    substring(c.relname::text FROM '^journal_(0|[1-9][0-9]*)$')::numeric AS lower,
                    (SELECT inhparent FROM pg_inherits WHERE inhrelid = c.oid) AS parent,
                    bool_and(a.attname <> 'operation_id' OR a.attcollation = '"C"'::regcollation) AS exact_ids,
                    string_agg(a.attname || ' ' || format_type(a.atttypid, a.atttypmod) ||
                        CASE WHEN a.attnotnull THEN '' ELSE '?' END, ',' ORDER BY a.attnum) AS columns
                FROM pg_namespace n
                JOIN pg_class c ON c.relnamespace = n.oid
                JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0
                WHERE n.nspname::text COLLATE "C" = $1 AND c.relkind NOT IN ('i', 'I')
                GROUP BY c.oid),
            fixed AS (
                SELECT * FROM relations
                WHERE name IN ('base', 'base_position', 'catalog', 'control', 'journal', 'leadership', 'leaderships', 'receipts')),
            journal AS (SELECT oid, columns FROM fixed WHERE name = 'journal' AND relkind = 'p')
            SELECT (SELECT count(*) FROM fixed) = 8 AND (SELECT bool_and(
                    relkind = CASE name WHEN 'journal' THEN 'p' ELSE 'r' END AND
                    relpersistence = 'p' AND exact_ids AND parent IS NULL AND
                    (name = 'journal' OR NOT EXISTS (SELECT FROM pg_inherits WHERE inhparent = fixed.oid)) AND
                    (name NOT IN ('receipts', 'leaderships', 'journal', 'base') OR EXISTS (
                        SELECT FROM pg_index WHERE indrelid = fixed.oid AND indisprimary AND indisvalid
                        AND indkey::text = CASE WHEN name IN ('receipts', 'leaderships') THEN '1' ELSE '1 2' END)) AND
                    (name, columns) IN (
                        ('catalog', 'data bytea'),
                        ('leadership', 'number bigint'),
                        ('leaderships', 'start_sequence numeric(20,0),number bigint'),
                        ('control', 'sequence numeric(20,0),last_root_id bigint,admission_state bytea,commits bigint'),
                        ('receipts', 'operation_id text,generation bigint,fingerprint bytea,admitted_at bigint,expires_at bigint,sequence numeric(20,0)?,outcome bytea'),
                        ('journal', 'sequence numeric(20,0),ordinal bigint,operation_id text,length bigint,effects bytea'),
                        ('base', 'type_id integer,key bytea,root_id bigint,data bytea'),
                        ('base_position', 'sequence numeric(20,0),state bytea,generation bigint')))
                FROM fixed)
            AND (SELECT coalesce(bool_and(lower IS NOT NULL AND relkind = 'r' AND (parent IS NULL OR (
                    parent = (SELECT oid FROM journal) AND relpersistence = 'p' AND exact_ids AND
                    lower % $2 = 0 AND columns = (SELECT columns FROM journal) AND
                    bound = format('FOR VALUES FROM (%L) TO (%L)', lower, lower + $2) AND
                    EXISTS (SELECT FROM pg_index WHERE indrelid = relations.oid AND indisprimary AND indisvalid
                        AND indkey::text = '1 2')))), true)
                FROM relations WHERE oid NOT IN (SELECT oid FROM fixed))
            AND NOT EXISTS (SELECT FROM pg_inherits WHERE inhparent = (SELECT oid FROM journal)
                AND inhrelid NOT IN (SELECT oid FROM relations WHERE lower IS NOT NULL))
            """);
        layout.Parameters.AddWithValue(_schemaName);
        layout.Parameters.AddWithValue((decimal)PostgreSqlSession.PartitionSpan);
        if (await connection.ReadScalarAsync(layout, cancellationToken).ConfigureAwait(false) is not true)
        {
            throw Incomplete();
        }

        // The engine checks the stored catalog before anything changes, so that a refused open leaves the store and
        // its leadership number as they were. The catalog is written only when the store is created, so it is what
        // the open would read after the advance.
        var stored = new NpgsqlCommand($"SELECT (SELECT data FROM ONLY {_quotedSchema}.catalog)");
        return await connection.ReadScalarAsync(stored, cancellationToken).ConfigureAwait(false) as byte[] ?? throw Incomplete();
    }

    // Takes the leadership of an existing store in the transaction of the open.
    private async Task<PostgreSqlSession> LeadAsync(StoreConnection connection, byte[] catalog, uint leadershipNonce,
        CancellationToken cancellationToken)
    {
        // Scalar subqueries reject duplicate rows and report a missing row as NULL.
        // ONLY confines the single-row tables to this store even if inheritance changes
        // after validation; the journal is read with its partitions. Any failure rolls
        // back the advance, also when the high half of the number runs out.
        // The advance waits for every transaction of an earlier master that still holds
        // the leadership, a move of the base among them. The head is read by a later
        // statement, whose snapshot holds what that transaction committed; a snapshot
        // taken before the wait would hold an older base position, behind partitions that
        // the earlier master may drop after its move.
        var advance = new NpgsqlCommand($"""
            WITH advanced AS (UPDATE ONLY {_quotedSchema}.leadership SET number = (((number >> 32) + 1) << 32) | $1 RETURNING number)
            SELECT (SELECT number FROM advanced)
            """);
        advance.Parameters.AddWithValue((long)leadershipNonce);
        if (await connection.ReadScalarAsync(advance, cancellationToken).ConfigureAwait(false) is not long number || number >> 32 <= 1)
        {
            throw Incomplete();
        }

        // The leadership of this open, in the place of one that wrote nothing. Its start is the last commit of the
        // earlier master, which only a statement after the advance is sure to see.
        var enter = new NpgsqlCommand($"""
            INSERT INTO {_quotedSchema}.leaderships (start_sequence, number)
                SELECT sequence, number FROM ONLY {_quotedSchema}.control, ONLY {_quotedSchema}.leadership
                ON CONFLICT (start_sequence) DO UPDATE SET number = excluded.number;
            DELETE FROM ONLY {_quotedSchema}.leaderships WHERE start_sequence <= (
                SELECT start_sequence FROM ONLY {_quotedSchema}.leaderships ORDER BY start_sequence DESC OFFSET {MostLeaderships} LIMIT 1)
            """);
        await connection.ExecuteAsync(enter, cancellationToken).ConfigureAwait(false);

        var read = new NpgsqlCommand($"""
            SELECT sequence, last_root_id, admission_state,
                EXISTS (SELECT FROM ONLY {_quotedSchema}.receipts),
                EXISTS (SELECT FROM {_quotedSchema}.journal WHERE sequence > control.sequence),
                (SELECT sequence FROM ONLY {_quotedSchema}.base_position),
                (SELECT state FROM ONLY {_quotedSchema}.base_position),
                ARRAY(SELECT substring(c.relname::text FROM '^journal_([0-9]+)$')::numeric
                    FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
                    WHERE i.inhparent = (SELECT j.oid FROM pg_class j JOIN pg_namespace n ON n.oid = j.relnamespace
                        WHERE n.nspname::text COLLATE "C" = $1 AND j.relname = 'journal')
                        AND NOT i.inhdetachpending),
                commits,
                ARRAY(SELECT number FROM ONLY {_quotedSchema}.leaderships ORDER BY start_sequence),
                ARRAY(SELECT start_sequence FROM ONLY {_quotedSchema}.leaderships ORDER BY start_sequence),
                (SELECT generation FROM ONLY {_quotedSchema}.base_position)
            FROM ONLY {_quotedSchema}.control
            """);
        read.Parameters.AddWithValue(_schemaName);
        return await connection.ReadAnswerAsync(read, ReadSessionAsync, cancellationToken).ConfigureAwait(false);

        async Task<PostgreSqlSession> ReadSessionAsync(NpgsqlDataReader reader, CancellationToken token)
        {
            if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.IsDBNull(5) || reader.IsDBNull(6))
            {
                throw Incomplete();
            }

            var leaderships = reader.GetFieldValue<long[]>(9).Zip(reader.GetFieldValue<decimal[]>(10),
                (each, start) => new LatticePersistenceLeadership(each, checked((ulong)start))).ToArray();
            var head = new LatticePersistenceHead(
                checked((ulong)reader.GetDecimal(0)), reader.GetInt64(1), reader.GetFieldValue<byte[]>(2), leaderships,
                checked((ulong)reader.GetDecimal(5)), reader.GetFieldValue<byte[]>(6));
            var partitions = reader.GetFieldValue<decimal[]>(7).Select(lower => checked((ulong)lower)).ToHashSet();
            var commits = reader.GetInt64(8);
            var baseTransactions = reader.GetInt64(11);
            // A store with only rejected operations still depends on the
            // original admission windows. A zero sequence alone cannot identify a new store.
            if (head.LastRootId < 0 || reader.GetBoolean(4) || head.BaseSequence > head.Sequence ||
                (head.AdmissionState.IsEmpty && (head.Sequence != 0 || head.LastRootId != 0 || reader.GetBoolean(3))) ||
                await reader.ReadAsync(token).ConfigureAwait(false))
            {
                throw Incomplete();
            }

            return new PostgreSqlSession(connection, _connectionString, _quotedSchema, catalog, number, head, commits, baseTransactions, partitions);
        }
    }

    private LatticeException Occupied() => new(LatticeErrorEnum.Unavailable,
        $"Another master owns the PostgreSQL store '{_schemaName}'.");

    private LatticeException Incomplete() => new(LatticeErrorEnum.Unavailable,
        $"The PostgreSQL store '{_schemaName}' is incomplete or incompatible.");
}
