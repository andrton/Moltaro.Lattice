namespace Moltaro.Lattice.TestNode;

// Items and Quantity: how many items the master holds and the sum of their quantities.
internal sealed record MasterReport(string Position, byte[] Schema, byte[] Catalog, int Items = 0, long Quantity = 0)
{
    // The catalog starts with its four-byte format version and the database UUID.
    public Guid DatabaseId => new(Catalog.AsSpan(4, 16), bigEndian: true);
}
