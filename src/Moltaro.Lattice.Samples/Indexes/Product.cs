namespace Moltaro.Lattice.Samples.Indexes;

// A product of the catalog in CatalogSample. People look for it by what its collections hold.
internal sealed class Product
{
    public long Id { get; set; }

    public string Kind { get; set; } = "";

    public string Name { get; set; } = "";

    // Every barcode printed on it: one of the manufacturer, one of the importer, and so on.
    public HashSet<string> Barcodes { get; set; } = [];

    // The words by which someone may look for it, which the application collects from the name, the maker and the article.
    public HashSet<string> Words { get; set; } = [];

    public List<Characteristic> Characteristics { get; set; } = [];

    // A price for each currency.
    public Dictionary<string, decimal> Prices { get; set; } = [];
}
