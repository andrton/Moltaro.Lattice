namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;

// An entity of ItemSchema, found by its number, by its code and by each of its tags.
internal sealed class Item
{
    public long Id { get; set; }

    public long Number { get; set; }

    public string Code { get; set; } = "";

    public string? Note { get; set; }

    public List<long> Tags { get; set; } = [];

    // Three tags that only this item has, in the order of the ids.
    public static Item Of(long id, long number, int note = 0) =>
        new() { Id = id, Number = number, Code = $"c{id:D6}", Note = new string('n', note), Tags = [(id * 10) + 1, (id * 10) + 2, (id * 10) + 3] };
}
