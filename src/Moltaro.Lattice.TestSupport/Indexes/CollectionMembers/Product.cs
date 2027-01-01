namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// An entity of CatalogSchema: it is found by any of its barcodes, words, characteristics and prices.
internal sealed class Product
{
    public long Id { get; set; }

    public string Kind { get; set; } = "";

    public HashSet<string> Barcodes { get; set; } = [];

    public HashSet<string> Words { get; set; } = [];

    public List<Characteristic> Characteristics { get; set; } = [];

    public Dictionary<string, decimal> Prices { get; set; } = [];
}
