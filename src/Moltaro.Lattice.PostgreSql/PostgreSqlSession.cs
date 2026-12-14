using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace Moltaro.Lattice.PostgreSql;

// One dedicated connection owns the store's advisory lock. The number binds the
// session to this acquisition (docs/design/operation-retry-protocol.md). The engine
// serializes use, including a complete replay, and closes once. A group uses one
// round trip to apply and check every statement, then one to commit. A disconnect
// before the second trip can only roll the transaction back.
internal sealed partial class PostgreSqlSession(
    NpgsqlConnection connection, string schema, byte[] catalog, long leadershipNumber,
    LatticePersistenceHead head) : ILatticePersistenceSession
{
    // The engine groups up to 32 operations. One statement handles that ordinary
    // group and at most 2 MiB of journal payload, well below PostgreSQL's array
    // limit. Additional statements still belong to the same transaction.
    private const int RowsPerStatement = 32;
    private const int FragmentBytes = 64 * 1024;
    private const int GroupBytes = RowsPerStatement * FragmentBytes;

    public ReadOnlyMemory<byte> Catalog { get; } = catalog;
    public LatticePersistenceHead HeadAtOpen { get; } = head;

    public ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("One transaction per group is not implemented yet.");

    private NpgsqlBatch Begin(out NpgsqlBatchCommand control, string change, string condition = "")
    {
        var batch = new NpgsqlBatch(connection);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN"));
        // The shared leadership lock precedes the control row and lasts through COMMIT.
        // A missing, duplicate or superseded leader cannot authorize the transition.
        control = new NpgsqlBatchCommand($"""
            UPDATE ONLY {schema}.control SET {change}
            WHERE (SELECT number FROM ONLY {schema}.leadership FOR SHARE) = $1 {condition}
            """);
        control.Parameters.AddWithValue(leadershipNumber);
        batch.BatchCommands.Add(control);
        return batch;
    }

    private void Append(NpgsqlBatch batch, List<int> counts, string[] ids,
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
            var insert = new NpgsqlBatchCommand($"""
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
            counts.Add(fragments.Count);
        }
    }

    private async ValueTask<bool> ExecuteAsync(NpgsqlBatch batch, List<int> counts, bool admitting, CancellationToken token)
    {
        try
        {
            await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            var commands = batch.BatchCommands;
            // BEGIN precedes control. Check every data statement before COMMIT.
            if (commands[1].Rows != 1)
            {
                throw Unavailable("Leadership or the committed counters changed.");
            }

            var duplicate = false;
            for (var index = 2; index < commands.Count; index++)
            {
                var expected = (ulong)counts[index - 2];
                if (commands[index].Rows == expected)
                {
                    continue;
                }

                if (admitting && commands[index].Rows < expected &&
                    await AllAdmittedAsync(commands[index], token).ConfigureAwait(false))
                {
                    duplicate = true;
                    continue;
                }

                throw Unavailable("The store did not change the expected number of receipts or journal fragments.");
            }

            if (duplicate)
            {
                await using var rollback = new NpgsqlCommand("ROLLBACK", connection);
                await rollback.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return false;
            }

            token.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            // A failed attempt ends this master. No COMMIT was sent, so discarding
            // the dedicated connection rolls the transaction back even at the deadline.
            await connection.DisposeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (error is LatticeException)
            {
                throw;
            }

            throw Unavailable("The PostgreSQL transaction failed before commit.", error);
        }

        await using var commit = new NpgsqlCommand("COMMIT", connection);
        try
        {
            await commit.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (PostgresException error) when (error.InvariantSeverity == "ERROR")
        {
            throw Unavailable("PostgreSQL refused the commit.", error);
        }
        catch (Exception error)
        {
            // The server may have committed even if the driver observed cancellation.
            throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome,
                "The PostgreSQL commit was not confirmed.", error);
        }
    }

    private async ValueTask<bool> AllAdmittedAsync(NpgsqlBatchCommand insert, CancellationToken token)
    {
        // A trigger can also suppress a row. A duplicate leaves every requested
        // ID present before rollback, including a repeat within this transaction.
        await using var check = new NpgsqlCommand($"""
            SELECT NOT EXISTS (
                SELECT FROM unnest($1::text[]) AS requested(id)
                WHERE NOT EXISTS (SELECT FROM ONLY {schema}.receipts WHERE operation_id = requested.id))
            """, connection);
        check.Parameters.AddWithValue(insert.Parameters[0].Value!);
        return await check.ExecuteScalarAsync(token).ConfigureAwait(false) is true;
    }

    private static LatticeException Unavailable(string message, Exception? error = null) =>
        new(LatticeErrorEnum.Unavailable, message, error);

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
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
