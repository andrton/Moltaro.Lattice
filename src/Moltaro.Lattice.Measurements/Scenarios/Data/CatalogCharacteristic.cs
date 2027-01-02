namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// One characteristic of a CatalogProduct. Text stands in no index.
internal sealed class CatalogCharacteristic
{
    public int Feature { get; set; }

    public decimal Number { get; set; }

    public string Text { get; set; } = "";
}
