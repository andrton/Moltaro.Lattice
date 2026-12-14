using System.Buffers;
using System.Runtime.CompilerServices;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

internal sealed partial class PostgreSqlSession
{
    public async ValueTask<LatticePersistenceReceipt?> FindReceiptAsync(
        LatticeOperationId operationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var find = new NpgsqlCommand($"""
            SELECT fingerprint, admitted_at, expires_at, sequence, outcome
            FROM ONLY {schema}.receipts WHERE operation_id = $1
            """, connection);
        find.Parameters.AddWithValue(operationId.ToString());
        try
        {
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var admission = new LatticePersistenceAdmission(operationId, reader.GetFieldValue<byte[]>(0),
                new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero), new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero));
            ulong? sequence = reader.IsDBNull(3) ? null : checked((ulong)reader.GetDecimal(3));
            var outcome = reader.IsDBNull(4) ? null : reader.GetFieldValue<byte[]>(4);
            if (admission.Fingerprint.Length != 32 || sequence == 0 || (sequence.HasValue && outcome is null) ||
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw Unavailable("The stored receipt is invalid or duplicated.");
            }

            var state = (sequence, outcome) switch
            {
                (null, null) => LatticeOperationStateEnum.Pending,
                (null, _) => LatticeOperationStateEnum.Rejected,
                _ => LatticeOperationStateEnum.Committed,
            };
            return new LatticePersistenceReceipt(admission, state, sequence, outcome);
        }
        catch (Exception error) when (error is not LatticeException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable("Could not read the PostgreSQL receipt.", error);
        }
    }

    public async IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
        ulong afterSequence, ulong throughSequence, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var select = new NpgsqlCommand($"""
            SELECT sequence, ordinal, operation_id, length, effects
            FROM ONLY {schema}.journal
            WHERE sequence > $1 AND sequence <= $2 ORDER BY sequence, ordinal
            """, connection);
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

        await using (reader.ConfigureAwait(false))
        {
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

                    entry = await ReadEntryAsync(reader, checked(++position), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not LatticeException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw Unavailable("Could not read the PostgreSQL journal.", error);
                }

                yield return entry;
            }
        }
    }

    private static async ValueTask<LatticeJournalEntry> ReadEntryAsync(
        NpgsqlDataReader reader, ulong position, CancellationToken token)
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
            var bytes = reader.GetFieldValue<byte[]>(4);
            if (reader.GetDecimal(0) != position || reader.GetInt64(1) != ordinal ||
                reader.GetString(2) != id || reader.GetInt64(3) != length ||
                bytes.Length > length - consumed || (length != 0 && bytes.Length == 0))
            {
                throw Unavailable("The journal contains a gap or inconsistent fragments.");
            }

            consumed += bytes.Length;
            ordinal++;
            if (last is null)
            {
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
