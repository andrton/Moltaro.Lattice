namespace Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

// Bound to the entity type "Order" of ShopSchema.
internal sealed class Order
{
    public long Id { get; set; }

    public string Region { get; set; } = "";

    public long Created { get; set; }

    public string? Status { get; set; }

    public decimal Total { get; set; }
}
