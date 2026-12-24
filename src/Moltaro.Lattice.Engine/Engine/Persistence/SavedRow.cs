using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Writes.Journaling;

namespace Moltaro.Lattice.Engine.Persistence;

// The bytes of one saved root (LatticeSavedRoot.Image), which only the engine reads: its entity type
// (Int32), its stored root ID (Int64), the sequence of its last mutation (UInt64) and its member mark, as
// the root entry holds it (RevisionParts.MemberMarkOf; UInt32), little-endian; then the image a child loads
// (BlockExport), whose layout version comes first; then the SHA-256 of all before it, so that a damaged row
// fails recovery instead of being read.
internal static class SavedRow
{
    public const int HeaderSize = sizeof(int) + sizeof(long) + sizeof(ulong) + sizeof(uint);

    public const int DigestSize = SHA256.HashSizeInBytes;

    public static void WriteHeader(Span<byte> header, uint typeId, long rootId, ulong lastMutation, uint memberMark)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(header, typeId);
        BinaryPrimitives.WriteInt64LittleEndian(header[4..], rootId);
        BinaryPrimitives.WriteUInt64LittleEndian(header[12..], lastMutation);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], memberMark);
    }

    // The header and the image of a row whose digest holds; damage otherwise.
    public static ReadOnlySequence<byte> Read(in ReadOnlySequence<byte> row, out uint typeId, out long rootId,
        out ulong lastMutation, out uint memberMark)
    {
        if (row.Length < HeaderSize + DigestSize)
        {
            throw DurableRecovery.Damaged();
        }

        Span<byte> stored = stackalloc byte[DigestSize];
        Span<byte> actual = stackalloc byte[DigestSize];
        row.Slice(row.Length - DigestSize).CopyTo(stored);
        Journal.Digest(row.Slice(0, row.Length - DigestSize), actual);
        if (!stored.SequenceEqual(actual))
        {
            throw DurableRecovery.Damaged();
        }

        Span<byte> header = stackalloc byte[HeaderSize];
        row.Slice(0, HeaderSize).CopyTo(header);
        typeId = BinaryPrimitives.ReadUInt32LittleEndian(header);
        rootId = BinaryPrimitives.ReadInt64LittleEndian(header[4..]);
        lastMutation = BinaryPrimitives.ReadUInt64LittleEndian(header[12..]);
        memberMark = BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);

        return row.Slice(HeaderSize, row.Length - HeaderSize - DigestSize);
    }
}
