using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes;

// The journal format, written and read here: one versioned logical transaction, independent of arena layout
// and provider fragmentation (milestone-1-engine-contract.md, "Independent base, journal and recovery").
// SHA-256 covers the header and every effect; zero effects is a successful no-op. An update, the fourth
// code on the wire, is read as a Replace with IsUpdate (JournalEffect).
internal static class Journal
{
    public const int HeaderSize = 64;
    public const int EffectSize = 25;
    private const byte Update = 4;

    // 2: an inserted or replaced root is its image (BlockExport), not its field values.
    public const int Version = 2;

    // Under the write lock: reserves stored root IDs for the unpublished insertions. Until commit, no published
    // root or committed counter changes.
    public static ReadOnlySequence<byte> Encode(PreparedWrite prepared, LatticeOperationId operationId, ulong sequence,
        int schemaVersion, Arena arena, RootTable roots, ref long lastRootId)
    {
        var changes = prepared.Changes;
        var fixedEnvelope = changes.IsEmpty || (changes.Length == 1 && changes[0].Kind == ChangeKindEnum.Delete);
        var capacity = HeaderSize + EffectSize + SHA256.HashSizeInBytes;
        capacity += (int)Math.Min(prepared.EncodedSize, TransferBuffer.PieceSize - capacity);
        var output = new JournalBuffer(arena.Budget, capacity, fixedEnvelope);
        try
        {
            var header = output.GetSpan(HeaderSize);
            output.Advance(HeaderSize);
            var reserved = lastRootId;
            foreach (ref readonly var change in changes)
            {
                ref var entry = ref roots.Entry(change.Handle);
                if (change.Kind == ChangeKindEnum.Insert)
                {
                    entry.StoredRootId = checked(++reserved);
                }

                WriteEffect(output, change, entry, prepared.Updates?.EffectOf(change.Member), arena);
            }

            var body = output.Sequence;
            WriteHeader(header, schemaVersion, sequence, operationId, body.Length - HeaderSize, changes.Length);
            Digest(body, output.GetSpan(SHA256.HashSizeInBytes));
            output.Advance(SHA256.HashSizeInBytes);
            lastRootId = reserved;
            return output.Sequence;
        }
        catch
        {
            output.Release();
            throw;
        }
    }

    // On every path, after the provider's borrow of the encoded bytes ends.
    public static void Release(ReadOnlySequence<byte> effects) =>
        ((JournalBuffer)effects.Start.GetObject()!).Release();

    // False when the header does not match the entry or the schema, or the digest does not match the bytes.
    // The provider assigns the sequence from the expected prefix; the header checks that it agrees with the
    // position sealed at encoding.
    public static bool TryOpen(in LatticeJournalEntry entry, int schemaVersion, out ReadOnlySequence<byte> effects,
        out int count)
    {
        var bytes = entry.Effects;
        const int DigestSize = SHA256.HashSizeInBytes;
        var length = bytes.Length - HeaderSize - DigestSize;
        effects = default;
        count = 0;
        if (length < 0)
        {
            return false;
        }

        Span<byte> actual = stackalloc byte[HeaderSize];
        Span<byte> expected = stackalloc byte[HeaderSize];
        bytes.Slice(0, HeaderSize).CopyTo(actual);
        count = BinaryPrimitives.ReadInt32LittleEndian(actual[^sizeof(int)..]);
        WriteHeader(expected, schemaVersion, entry.Sequence, entry.OperationId, length, count);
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
            !input.TryReadLittleEndian(out long rootId) || !input.TryReadLittleEndian(out long lastMutation))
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
        effect = new JournalEffect(kind, code == Update, (uint)typeId, (uint)member, rootId, lastMutation, body);
        return true;
    }

    private static void WriteHeader(Span<byte> header, int schemaVersion, ulong sequence, LatticeOperationId id,
        long payloadLength, int count)
    {
        "LATJ"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], schemaVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(header[12..], sequence);
        BinaryPrimitives.WriteUInt64LittleEndian(header[20..], id.History);
        BinaryPrimitives.WriteInt64LittleEndian(header[28..], id.Generation);
        id.Value.TryWriteBytes(header[36..], bigEndian: true, out _);
        BinaryPrimitives.WriteInt64LittleEndian(header[52..], payloadLength);
        BinaryPrimitives.WriteInt32LittleEndian(header[60..], count);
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
        BinaryPrimitives.WriteInt64LittleEndian(envelope[9..], entry.StoredRootId);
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
