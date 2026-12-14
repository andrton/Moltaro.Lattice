namespace Moltaro.Lattice.TestNode;

internal sealed record MasterReport(string Position, byte[] Schema, byte[] Catalog)
{
    // The catalog starts with its four-byte format version and the database UUID.
    public Guid DatabaseId => new(Catalog.AsSpan(4, 16), bigEndian: true);
}
