using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes.Journaling;

// The journal format, written and read here: one versioned logical transaction, independent of arena layout
// and provider fragmentation (milestone-1-engine-contract.md, "Independent base, journal and recovery").
// SHA-256 covers the header and every effect; zero effects is a successful no-op. An update, the fourth
// code on the wire, is read as a Replace with IsUpdate (JournalEffect).
internal static class Journal
{
    public const int HeaderSize = 72;
    public const int EffectSize = 25;
    private const byte Update = 4;

    // Where the header holds its leadership.
    private const int LeadershipOffset = 20;

    // 3 adds to 2 the leadership that wrote the transaction. 2: an inserted or replaced root is its image
    // (BlockExport), not its field values.
    public const int Version = 3;

    // Under the write lock: numbers the lifetimes of the unpublished insertions, and stores each number in the entry
    // RootTable.Add left at 0, before anything publishes the entry. Until commit, no published root or committed
    // counter changes; the master sets the last number as the mark of a pass before it publishes the group
    // (DurableStore.LastNumber). The buffer takes over the charge the preparation reserved for the entry
    // (Length), or is not charged when the entry has a fixed envelope (HasFixedEnvelope). An entry not as long as
    // the preparation measured is a defect of the encoding and fails the write (LengthDefect).
    public static ReadOnlySequence<byte> Encode(PreparedWrite prepared, LatticeOperationId operationId, ulong sequence,
        long leadership, int schemaVersion, Arena arena, RootTable roots, ref long lastNumber)
    {
        var changes = prepared.Changes;
        var charged = !HasFixedEnvelope(changes);
        var length = charged ? prepared.TakeJournalCharge() : Length(prepared, arena);
        var output = new JournalBuffer(length, charged);
        try
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            WriteHeader(header, schemaVersion, sequence, leadership, operationId, length - HeaderSize - SHA256.HashSizeInBytes, changes.Length);
            output.Write(header);
            var reserved = lastNumber;
            foreach (ref readonly var change in changes)
            {
                ref var entry = ref roots.Entry(change.Handle);
                if (change.Kind == ChangeKindEnum.Insert)
                {
                    entry.LifetimeNumber = checked(++reserved);
                }

                WriteEffect(output, change, entry, prepared.Updates?.EffectOf(change.Member), arena);
            }

            Digest(output.Sequence, output.GetSpan(SHA256.HashSizeInBytes));
            output.Advance(SHA256.HashSizeInBytes);
            if (output.Sequence.Length != length)
            {
                throw LengthDefect();
            }

            lastNumber = reserved;
            return output.Sequence;
        }
        catch
        {
            output.Release(arena.Budget);
            throw;
        }
    }

    // An entry longer or shorter than its preparation measured: a defect of the engine, reported as the engine
    // reports another inner mismatch.
    public static LatticeException LengthDefect() =>
        new(LatticeErrorEnum.Unavailable, "The journal entry is not as long as its preparation measured.");

    // The bytes of the entry Encode writes for the prepared write, measured once its changes are prepared: its
    // header, the envelope and the body of each effect, and the digest.
    public static long Length(PreparedWrite prepared, Arena arena)
    {
        var length = (long)HeaderSize + SHA256.HashSizeInBytes;
        foreach (ref readonly var change in prepared.Changes)
        {
            length += EffectSize;
            if (prepared.Updates?.EffectOf(change.Member) is { } sparse)
            {
                length += sizeof(long) + sparse.CommandBytes;
            }
            else if (change.Kind != ChangeKindEnum.Delete)
            {
                length += sizeof(long) + BlockExport.Length(arena, change.Table.Layout, change.Root);
            }
        }

        return length;
    }

    // An entry of no change or of one delete: its fixed envelope is covered by the estimate of its write, and
    // its buffer is not charged.
    public static bool HasFixedEnvelope(ReadOnlySpan<PreparedChange> changes) =>
        changes.IsEmpty || (changes.Length == 1 && changes[0].Kind == ChangeKindEnum.Delete);

    // On every path, after the provider's borrow of the encoded bytes ends: what the buffer holds of the budget.
    public static void Release(ReadOnlySequence<byte> effects, MemoryBudget budget) =>
        ((JournalBuffer)effects.Start.GetObject()!).Release(budget);

    // False when the header does not match the entry or the schema, or the digest does not match the bytes.
    // The provider assigns the sequence from the expected prefix; the header checks that it agrees with the
    // position sealed at encoding. The leadership is the one that wrote the entry, as its header names it.
    public static bool TryOpen(in LatticeJournalEntry entry, int schemaVersion, out long leadership,
        out ReadOnlySequence<byte> effects, out int count)
    {
        var bytes = entry.Effects;
        const int DigestSize = SHA256.HashSizeInBytes;
        var length = bytes.Length - HeaderSize - DigestSize;
        leadership = 0;
        effects = default;
        count = 0;
        if (length < 0)
        {
            return false;
        }

        Span<byte> actual = stackalloc byte[HeaderSize];
        Span<byte> expected = stackalloc byte[HeaderSize];
        bytes.Slice(0, HeaderSize).CopyTo(actual);
        leadership = BinaryPrimitives.ReadInt64LittleEndian(actual[LeadershipOffset..]);
        count = BinaryPrimitives.ReadInt32LittleEndian(actual[^sizeof(int)..]);
        WriteHeader(expected, schemaVersion, entry.Sequence, leadership, entry.OperationId, length, count);
        if (!actual.SequenceEqual(expected) || count < 0 || count > length / EffectSize)
        {
            return false;
        }

        bytes.Slice(bytes.Length - DigestSize).CopyTo(actual);
        Digest(bytes.Slice(0, bytes.Length - DigestSize), expected);
        if (!actual[..DigestSize].SequenceEqual(expected[..DigestSize]))
        {
            return false;
        }

        effects = bytes.Slice(HeaderSize, length);
        return true;
    }

    // Reads the envelope of one effect and its body; false when either is malformed.
    public static bool TryReadEffect(ref SequenceReader<byte> input, out JournalEffect effect)
    {
        effect = default;
        if (!input.TryRead(out var code) || !input.TryReadLittleEndian(out int typeId) ||
            !input.TryReadLittleEndian(out int member) || member < 0 ||
            !input.TryReadLittleEndian(out long lifetimeNumber) || !input.TryReadLittleEndian(out long lastMutation))
        {
            return false;
        }

        var image = code is (byte)ChangeKindEnum.Insert or (byte)ChangeKindEnum.Replace;
        if (!image && code != Update && code != (byte)ChangeKindEnum.Delete)
        {
            return false;
        }

        var body = default(ReadOnlySequence<byte>);
        if (image || code == Update)
        {
            if (!input.TryReadLittleEndian(out long length) || length < 0 || length > input.Remaining)
            {
                return false;
            }

            body = input.UnreadSequence.Slice(0, length);
            input.Advance(length);
        }

        var kind = code == Update ? ChangeKindEnum.Replace : (ChangeKindEnum)code;
        effect = new JournalEffect(kind, code == Update, (uint)typeId, (uint)member, lifetimeNumber, lastMutation, body);
        return true;
    }

    private static void WriteHeader(Span<byte> header, int schemaVersion, ulong sequence, long leadership,
        LatticeOperationId id, long payloadLength, int count)
    {
        "LATJ"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], schemaVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(header[12..], sequence);
        BinaryPrimitives.WriteInt64LittleEndian(header[LeadershipOffset..], leadership);
        BinaryPrimitives.WriteUInt64LittleEndian(header[28..], id.History);
        BinaryPrimitives.WriteInt64LittleEndian(header[36..], id.Generation);
        id.Value.TryWriteBytes(header[44..], bigEndian: true, out _);
        BinaryPrimitives.WriteInt64LittleEndian(header[60..], payloadLength);
        BinaryPrimitives.WriteInt32LittleEndian(header[68..], count);
    }

    public static void Digest(in ReadOnlySequence<byte> body, Span<byte> destination)
    {
        if (body.IsSingleSegment)
        {
            SHA256.HashData(body.FirstSpan, destination);
            return;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var piece in body)
        {
            hash.AppendData(piece.Span);
        }

        hash.GetHashAndReset(destination);
    }

    // A lifetime and its predecessor are enough to identify a delete or
    // update. A delete therefore fits its fixed reserve for any key length.
    private static void WriteEffect(JournalBuffer output, in PreparedChange change, in RootEntry entry,
        SparseChange? update, Arena arena)
    {
        var envelope = output.GetSpan(EffectSize);
        envelope[0] = update.HasValue ? Update : (byte)change.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(envelope[1..], change.Table.EntityType.Id);
        BinaryPrimitives.WriteUInt32LittleEndian(envelope[5..], change.Member);
        BinaryPrimitives.WriteInt64LittleEndian(envelope[9..], entry.LifetimeNumber);
        BinaryPrimitives.WriteUInt64LittleEndian(envelope[17..], entry.LastMutationSequence);
        output.Advance(EffectSize);

        var layout = change.Table.Layout;
        if (update is { } sparse)
        {
            BinaryPrimitives.WriteInt64LittleEndian(output.GetSpan(sizeof(long)), sparse.CommandBytes);
            output.Advance(sizeof(long));
            UpdateCommands.Write(output, layout.Structure, sparse.Commands, rfcGuids: true);
        }
        else if (change.Kind != ChangeKindEnum.Delete)
        {
            // The prepared root in the image children load (BlockExport). It has the
            // stored spelling of a replaced key even for a batch or a forwarded write.
            BinaryPrimitives.WriteInt64LittleEndian(output.GetSpan(sizeof(long)), BlockExport.Length(arena, layout, change.Root));
            output.Advance(sizeof(long));
            BlockExport.Write(output, arena, layout, change.Root);
        }
    }
}
