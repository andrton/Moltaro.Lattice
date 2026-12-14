using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Persistence;

// One opaque value per store. The provider preserves the outer boundary. The last
// 32 bytes protect the complete header and the exact binary schema that follows it.
// The digest detects damage, not authorship. See milestone-1-engine-contract.md.
internal static class DurableCatalog
{
    private const int Version = 1;
    private const int IdentityOffset = sizeof(int);
    private const int HistoryOffset = IdentityOffset + 16;
    private const int HeaderSize = HistoryOffset + sizeof(ulong);
    private const int DigestSize = SHA256.HashSizeInBytes;

    public static ReadOnlyMemory<byte>? Create(LatticeSchema? schema)
    {
        if (schema is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        buffer.Position = HeaderSize;
        schema.Save(buffer);
        buffer.SetLength(buffer.Length + DigestSize);

        var catalog = buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
        var body = catalog.Span[..^DigestSize];
        BinaryPrimitives.WriteInt32LittleEndian(body, Version);
        Guid.NewGuid().TryWriteBytes(body[IdentityOffset..], bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64LittleEndian(body[HistoryOffset..], NewHistory());
        SHA256.HashData(body, catalog.Span[^DigestSize..]);
        return catalog;
    }

    public static ulong NewHistory() => (ulong)Random.Shared.NextInt64(1, long.MaxValue);

    public static (Guid Id, ulong History, LatticeSchema Schema) Read(
        ReadOnlySpan<byte> catalog, ReadOnlyMemory<byte>? candidate)
    {
        if (catalog.Length <= HeaderSize + DigestSize)
        {
            throw Unreadable();
        }

        var body = catalog[..^DigestSize];
        Span<byte> digest = stackalloc byte[DigestSize];
        SHA256.HashData(body, digest);
        if (!digest.SequenceEqual(catalog[^DigestSize..]) || BinaryPrimitives.ReadInt32LittleEndian(body) != Version)
        {
            throw Unreadable();
        }

        var id = new Guid(body[IdentityOffset..HistoryOffset], bigEndian: true);
        var history = BinaryPrimitives.ReadUInt64LittleEndian(body[HistoryOffset..]);
        if (id == Guid.Empty || history == 0)
        {
            throw Unreadable();
        }

        // Validate even on a mismatch. A broken store is unavailable regardless of
        // which schema the caller supplies. Load leaves any trailing bytes unread.
        var saved = body[HeaderSize..];
        using var stream = new MemoryStream(saved.ToArray(), writable: false);
        LatticeSchema schema;
        try
        {
            schema = LatticeSchema.Load(stream);
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.InvalidSchema)
        {
            throw Unreadable(exception);
        }

        if (stream.Position != stream.Length)
        {
            throw Unreadable();
        }

        if (candidate is { } supplied && !saved.SequenceEqual(supplied.Span[HeaderSize..^DigestSize]))
        {
            throw new LatticeException(LatticeErrorEnum.InvalidSchema, "The supplied schema differs from the saved schema.");
        }

        return (id, history, schema);
    }

    private static LatticeException Unreadable(Exception? cause = null) =>
        new(LatticeErrorEnum.Unavailable, "The persistent catalog is damaged or has an unsupported format.", cause);
}
