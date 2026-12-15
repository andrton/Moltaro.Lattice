using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Persistence;

// What a checkpoint saves with the position of the base (LatticePersistenceHead.BaseState), and what
// recovery checks before it reads a row: the base was saved for this store, by a build of this layout of
// a root, at the position the provider holds; and what was there at it, by which the tables are sized
// before the load. The provider keeps the bytes; only the engine reads them.
//
// Little-endian: the format of these bytes (Int32), the layout version of a root image (UInt32), the
// digest of the catalog of the store, its last 32 bytes, which cover its identity and its schema, the
// position (UInt64), the last stored root ID at it, the live bytes of the arena and the number of texts
// (Int64 each), the number of entity types (Int32) and for each its type id (Int32) and root count
// (Int64); then the SHA-256 of all before it.
internal sealed class BaseState
{
    private const int Format = 1;

    private const int CatalogDigestOffset = sizeof(int) + sizeof(uint);

    private const int DigestSize = SHA256.HashSizeInBytes;

    private const int FixedSize = CatalogDigestOffset + DigestSize + sizeof(ulong) + (3 * sizeof(long)) + sizeof(int);

    private const int TypeSize = sizeof(int) + sizeof(long);

    private BaseState(long lastRootId, long[] counts)
    {
        LastRootId = lastRootId;
        Counts = counts;
    }

    // The last stored root ID at the position.
    public long LastRootId { get; }

    // The roots of each entity type at the position, in the order of the schema.
    public long[] Counts { get; }

    // Under the lock of the writes, at the position: the bytes to save with it.
    public static byte[] Write(ReadOnlySpan<byte> catalog, ulong position, long lastRootId, long liveBytes, long texts,
        IReadOnlyList<EntityTable> tables)
    {
        var bytes = new byte[FixedSize + (tables.Count * TypeSize) + DigestSize];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span, Format);
        BinaryPrimitives.WriteUInt32LittleEndian(span[sizeof(int)..], RootLayout.Version);
        catalog[^DigestSize..].CopyTo(span[CatalogDigestOffset..]);
        var at = CatalogDigestOffset + DigestSize;
        BinaryPrimitives.WriteUInt64LittleEndian(span[at..], position);
        BinaryPrimitives.WriteInt64LittleEndian(span[(at + 8)..], lastRootId);
        BinaryPrimitives.WriteInt64LittleEndian(span[(at + 16)..], liveBytes);
        BinaryPrimitives.WriteInt64LittleEndian(span[(at + 24)..], texts);
        BinaryPrimitives.WriteInt32LittleEndian(span[(at + 32)..], tables.Count);
        at = FixedSize;
        foreach (var table in tables)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span[at..], table.EntityType.Id);
            BinaryPrimitives.WriteInt64LittleEndian(span[(at + sizeof(int))..], table.Count);
            at += TypeSize;
        }

        SHA256.HashData(span[..at], span[at..]);
        return bytes;
    }

    // The state of the base the head names, or null while no checkpoint has moved its position. Damage
    // when the bytes are damaged or missing, of another format, layout or store, or of another position.
    public static BaseState? Read(in LatticePersistenceHead head, ReadOnlySpan<byte> catalog, IReadOnlyList<EntityTable> tables)
    {
        var bytes = head.BaseState.Span;
        if (head.BaseSequence == 0 && bytes.IsEmpty)
        {
            return null;
        }

        if (bytes.Length != FixedSize + (tables.Count * TypeSize) + DigestSize)
        {
            throw DurableRecovery.Damaged();
        }

        Span<byte> digest = stackalloc byte[DigestSize];
        SHA256.HashData(bytes[..^DigestSize], digest);
        var at = CatalogDigestOffset + DigestSize;
        if (!digest.SequenceEqual(bytes[^DigestSize..]) ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes) != Format ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[sizeof(int)..]) != RootLayout.Version ||
            !bytes.Slice(CatalogDigestOffset, DigestSize).SequenceEqual(catalog[^DigestSize..]) ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]) != head.BaseSequence ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[(at + 32)..]) != tables.Count)
        {
            throw DurableRecovery.Damaged();
        }

        var lastRootId = BinaryPrimitives.ReadInt64LittleEndian(bytes[(at + 8)..]);
        if (lastRootId < 0 || lastRootId > head.LastRootId)
        {
            throw DurableRecovery.Damaged();
        }

        var counts = new long[tables.Count];
        at = FixedSize;
        for (var index = 0; index < tables.Count; index++)
        {
            counts[index] = BinaryPrimitives.ReadInt64LittleEndian(bytes[(at + sizeof(int))..]);
            if (BinaryPrimitives.ReadInt32LittleEndian(bytes[at..]) != tables[index].EntityType.Id || counts[index] < 0)
            {
                throw DurableRecovery.Damaged();
            }

            at += TypeSize;
        }

        return new BaseState(lastRootId, counts);
    }
}
