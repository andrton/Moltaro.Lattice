namespace Moltaro.Lattice.Samples.Indexes;

// One characteristic of a Product: what it describes, such as the diameter or the material, and its value, a number or a
// text. The other one of the two is null.
internal sealed class Characteristic
{
    public int Feature { get; set; }

    public decimal? Number { get; set; }

    public string? Text { get; set; }
}
