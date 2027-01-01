namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// What a Product says of one of its features: a number or a text.
internal sealed class Characteristic
{
    public int Feature { get; set; }

    public decimal? Number { get; set; }

    public string? Text { get; set; }
}
