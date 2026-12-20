using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Persistence;

// One opaque value per store. The provider preserves the outer boundary. The header holds the database name
// the store was created with, in the field of the handshake (Replication.NameField). The last 32 bytes protect
// the complete header and the exact binary schema that follows it. The digest detects damage, not authorship.
// See milestone-1-engine-contract.md.
internal sealed class DurableCatalog
{
    private const int Version = 2;
    private const int IdentityOffset = sizeof(int);
    private const int HistoryOffset = IdentityOffset + 16;
    private const int NameOffset = HistoryOffset + sizeof(ulong);
    private const int HeaderSize = NameOffset + NameField.Size;
    private const int DigestSize = SHA256.HashSizeInBytes;

    public DurableCatalog(LatticeSchema schema, string databaseName)
    {
        Layout = new DatabaseLayout(schema);
        using var buffer = new MemoryStream();
        buffer.Position = HeaderSize;
        schema.Save(buffer);
        buffer.SetLength(buffer.Length + DigestSize);

        var catalog = buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
        var body = catalog.Span[..^DigestSize];
        BinaryPrimitives.WriteInt32LittleEndian(body, Version);
        Guid.NewGuid().TryWriteBytes(body[IdentityOffset..], bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64LittleEndian(body[HistoryOffset..], NewHistory());
        NameField.Write(body[NameOffset..], databaseName);
        SHA256.HashData(body, catalog.Span[^DigestSize..]);
        Bytes = catalog;
    }

    private DatabaseLayout Layout { get; }

    public ReadOnlyMemory<byte> Bytes { get; }

    public static ulong NewHistory() => (ulong)Random.Shared.NextInt64(1, long.MaxValue);

    // The stored name is read before the schema: a store of another name is refused for its name, whatever its schema.
    public static (Guid Id, ulong History, DatabaseLayout Layout) Read(
        ReadOnlySpan<byte> catalog, DurableCatalog? candidate, string databaseName)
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
        var name = NameField.Read(body[NameOffset..]);
        if (id == Guid.Empty || history == 0 || name is null || !LatticeDatabaseOptions.IsDatabaseName(name))
        {
            throw Unreadable();
        }

        if (name != databaseName)
        {
            throw new LatticeException(LatticeErrorEnum.InvalidConfiguration,
                $"The durable store was created for the database '{name}', and this master is configured for '{databaseName}'. Check {nameof(LatticeDatabaseOptions.PersistenceProvider)} and {nameof(LatticeDatabaseOptions.DatabaseName)} of this master.");
        }

        // Equality to the complete, locally saved form proves validity and keeps
        // the field and type handles of records built from the supplied schema.
        var saved = body[HeaderSize..];
        if (candidate is not null && saved.SequenceEqual(candidate.Bytes.Span[HeaderSize..^DigestSize]))
        {
            return (id, history, candidate.Layout);
        }

        // Validate even on a mismatch. A broken store is unavailable regardless of
        // which schema the caller supplies. Load leaves any trailing bytes unread.
        using var stream = new MemoryStream(saved.ToArray(), writable: false);
        DatabaseLayout layout;
        try
        {
            var schema = LatticeSchema.Load(stream);
            if (stream.Position != stream.Length)
            {
                throw Unreadable();
            }

            layout = new DatabaseLayout(schema);
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.InvalidSchema)
        {
            throw Unreadable(exception);
        }

        if (candidate is not null)
        {
            throw new LatticeException(LatticeErrorEnum.InvalidSchema, "The supplied schema differs from the saved schema.");
        }

        return (id, history, layout);
    }

    private static LatticeException Unreadable(Exception? cause = null) =>
        new(LatticeErrorEnum.Unavailable, "The persistent catalog is damaged or has an unsupported format.", cause);
}
