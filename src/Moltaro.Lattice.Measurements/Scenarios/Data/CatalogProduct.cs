namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// A product of ProductCatalog. Name and Price stand in no index.
internal sealed class CatalogProduct
{
    public long Id { get; set; }

    public string Name { get; set; } = "";

    public int Type { get; set; }

    public decimal Price { get; set; }

    public HashSet<string> Words { get; set; } = [];

    public HashSet<string> Barcodes { get; set; } = [];

    public List<CatalogCharacteristic> Characteristics { get; set; } = [];
}
