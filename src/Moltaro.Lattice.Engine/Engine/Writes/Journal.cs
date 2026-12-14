using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes;

// One versioned logical transaction, independent of arena layout and provider
// fragmentation (milestone-1-engine-contract.md, "Independent base, journal
// and recovery"). SHA-256 covers the header and every effect. The provider
// assigns the sequence from the expected prefix, and replay checks that it
// agrees with the position sealed here. Zero effects is a successful no-op.
//
// Under the write lock the group reserves IDs for unpublished insertions.
// Until commit, no published root or committed counter changes. Release the
// encoded bytes on every path after the provider's borrow ends.
internal static class Journal
{
    public const int HeaderSize = 64;
    public const int EffectSize = 25;
    public const byte Update = 4;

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

    public static void Release(ReadOnlySequence<byte> effects) =>
        ((JournalBuffer)effects.Start.GetObject()!).Release();

    public static void WriteHeader(Span<byte> header, int schemaVersion, ulong sequence, LatticeOperationId id,
        long payloadLength, int count)
    {
        "LATJ"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], 1);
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
            // Read only this prepared root. It has the stored spelling of a
            // replaced key even for a batch or a write forwarded by a child.
            var type = change.Table.EntityType;
            var values = new object?[type.FieldsByOrdinal.Length];
            RootValues.Read(new RootReader(arena, layout, change.Root), type, values);
            foreach (var field in type.FieldsByOrdinal)
            {
                UpdateOperands.Write(output, layout.Structure, field.Ordinal, values[field.Ordinal], rfcGuids: true);
            }
        }
    }
}
