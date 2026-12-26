using System.Buffers;
using System.Data;
using System.Runtime.CompilerServices;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

internal sealed partial class PostgreSqlSession
{
    // A lookup on a connection that has ended reports the loss of the leadership, as a commit does, so that the
    // engine takes the leadership back and reads again; an error the server reports for the statement leaves the
    // connection, and the leadership, as they were.
    public async ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> FindReceiptsAsync(
        ReadOnlyMemory<LatticeOperationId> operationIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.FullState != ConnectionState.Open)
        {
            throw LeadershipLost();
        }

        if (operationIds.IsEmpty)
        {
            return [];
        }

        var ids = operationIds.ToArray();
        await using var find = new NpgsqlCommand($"""
            SELECT operation_id, fingerprint, admitted_at, expires_at, sequence, outcome
            FROM ONLY {schema}.receipts WHERE operation_id = ANY($1)
            """, connection);
        find.Parameters.AddWithValue(ids.Select(id => id.ToString()).ToArray());
        try
        {
            var found = await find.ReadAnswerAsync(ReadReceiptsAsync, cancellationToken).ConfigureAwait(false);
            return [.. ids.Select(id => found.TryGetValue(id, out var receipt) ? receipt : (LatticePersistenceReceipt?)null)];
        }
        catch (Exception error) when (error is not LatticeException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (connection.FullState != ConnectionState.Open)
            {
                throw LeadershipLost(error);
            }

            throw Unavailable("Could not read the PostgreSQL receipts.", error);
        }

        async Task<Dictionary<LatticeOperationId, LatticePersistenceReceipt>> ReadReceiptsAsync(NpgsqlDataReader reader)
        {
            var found = new Dictionary<LatticeOperationId, LatticePersistenceReceipt>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var admission = new LatticePersistenceAdmission(LatticeOperationId.Parse(reader.GetString(0)), reader.GetFieldValue<byte[]>(1),
                    new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero), new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero));
                ulong? sequence = reader.IsDBNull(4) ? null : checked((ulong)reader.GetDecimal(4));
                var outcome = reader.GetFieldValue<byte[]>(5);
                var state = sequence.HasValue ? LatticeOperationStateEnum.Committed : LatticeOperationStateEnum.Rejected;
                if (admission.Fingerprint.Length != 32 || sequence == 0 ||
                    !found.TryAdd(admission.OperationId, new LatticePersistenceReceipt(admission, state, sequence, outcome)))
                {
                    throw Unavailable("The stored receipt is invalid or duplicated.");
                }
            }

            return found;
        }
    }

    // The read of the open, before the first commit, runs on the connection of the leader. A later read is one
    // for the base, which may run while commits do (ILatticePersistenceSession): it runs on the maintenance
    // connection, under _maintaining.
    public async IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
        ulong afterSequence, ulong throughSequence, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_committedOnce)
        {
            await foreach (var entry in ReadEntriesAsync(connection, afterSequence, throughSequence, cancellationToken)
                .ConfigureAwait(false))
            {
                yield return entry;
            }

            yield break;
        }

        await _maintaining.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var maintenance = await MaintenanceAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var entry in ReadEntriesAsync(maintenance, afterSequence, throughSequence, cancellationToken)
                .ConfigureAwait(false))
            {
                yield return entry;
            }
        }
        finally
        {
            _maintaining.Release();
        }
    }

    private async IAsyncEnumerable<LatticeJournalEntry> ReadEntriesAsync(NpgsqlConnection source,
        ulong afterSequence, ulong throughSequence, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var select = new NpgsqlCommand($"""
            SELECT sequence, ordinal, operation_id, length, effects
            FROM {schema}.journal
            WHERE sequence > $1 AND sequence <= $2 ORDER BY sequence, ordinal
            """, source);
        select.Parameters.AddWithValue((decimal)afterSequence);
        select.Parameters.AddWithValue((decimal)throughSequence);
        NpgsqlDataReader reader;
        try
        {
            reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not open the PostgreSQL journal.", error);
        }

        try
        {
            // The caller consumes one entry before advancing. ReadAsync buffers
            // each row with cancellation, so GetBytes needs no synchronous I/O.
            // One extra byte exposes a field longer than its declared entry.
            var buffer = new byte[FragmentBytes + 1];
            var position = afterSequence;
            while (true)
            {
                LatticeJournalEntry entry;
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if (position != throughSequence)
                        {
                            throw Unavailable("The PostgreSQL journal ends before the requested position.");
                        }

                        yield break;
                    }

                    entry = await ReadEntryAsync(reader, checked(++position), buffer, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not LatticeException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw Unavailable("Could not read the PostgreSQL journal.", error);
                }

                yield return entry;
            }
        }
        finally
        {
            await EndAsync(reader, cancellationToken).ConfigureAwait(false);
        }
    }

    // The end of a read that may be left with much unread: reads the rest under the token first, which the disposal of
    // the reader would do without one, for as long as a silent network lasts.
    private static async ValueTask EndAsync(NpgsqlDataReader reader, CancellationToken token)
    {
        try
        {
            await using (reader.ConfigureAwait(false))
            {
                await reader.NextResultAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The caller has what it read, or a failure of its own. Npgsql closes the reader with a connection that ended,
            // and a call on it then throws. A connection that ends here is found by its next use.
        }
    }

    private static async ValueTask<LatticeJournalEntry> ReadEntryAsync(
        NpgsqlDataReader reader, ulong position, byte[] buffer, CancellationToken token)
    {
        var id = reader.GetString(2);
        var operation = LatticeOperationId.Parse(id);
        var length = reader.GetInt64(3);
        long ordinal = 0;
        long consumed = 0;
        JournalFragment? first = null;
        JournalFragment? last = null;
        do
        {
            // Only the first field can borrow the buffer. A small entry can
            // still span rows, so later fields must leave that prefix intact.
            ReadOnlyMemory<byte> bytes;
            if (ordinal == 0 && length <= FragmentBytes)
            {
                var count = (int)reader.GetBytes(4, 0, buffer, 0, buffer.Length);
                bytes = buffer.AsMemory(0, count);
            }
            else
            {
                bytes = reader.GetFieldValue<byte[]>(4);
            }

            if (reader.GetDecimal(0) != position || reader.GetInt64(1) != ordinal ||
                (ordinal != 0 && (reader.GetString(2) != id || reader.GetInt64(3) != length)) ||
                bytes.Length > length - consumed || (length != 0 && bytes.Length == 0))
            {
                throw Unavailable("The journal contains a gap or inconsistent fragments.");
            }

            consumed += bytes.Length;
            ordinal++;
            if (last is null)
            {
                if (consumed == length)
                {
                    return new LatticeJournalEntry(position, operation, new ReadOnlySequence<byte>(bytes));
                }

                first = last = new JournalFragment(bytes);
            }
            else
            {
                last = last.Append(bytes);
            }

            if (consumed == length)
            {
                return new LatticeJournalEntry(position, operation,
                    new ReadOnlySequence<byte>(first!, 0, last, last.Memory.Length));
            }
        }
        while (await reader.ReadAsync(token).ConfigureAwait(false));

        throw Unavailable("A journal entry ended before its declared length.");
    }
}
