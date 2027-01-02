namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// A state of an entity of BeginningsProbes, with its texts as the letters they were made of.
internal sealed record Page(long Id)
{
    public Spelling? Kind { get; init; }

    public Spelling? Exact { get; init; }

    public Spelling? Folded { get; init; }

    public Spelling? Region { get; init; }

    public int[] Numbers { get; init; } = [0, 0, 0, 0];

    public Spelling?[] Words { get; init; } = [];

    public Spelling[] Codes { get; init; } = [];

    public PageLine?[] Lines { get; init; } = [];

    public (Spelling Key, Spelling? Value)[] Names { get; init; } = [];

    public LatticeRecord ToRecord(LatticeSchema schema)
    {
        schema.TryGetEntityType(PageSchema.EntityType, out var type);
        schema.TryGetOwnedType("Line", out var ofLine);

        return new LatticeRecord(type!)
        {
            ["Id"] = Id,
            ["Kind"] = Kind?.Text,
            ["Exact"] = Exact?.Text,
            ["Folded"] = Folded?.Text,
            ["Region"] = Region?.Text,
            ["A"] = Numbers[0],
            ["B"] = Numbers[1],
            ["C"] = Numbers[2],
            ["D"] = Numbers[3],
            ["Words"] = Words.Select(word => word?.Text).ToList(),
            ["Codes"] = Codes.Select(code => code.Text).ToHashSet(),
            ["Lines"] = Lines.Select(line => line is null ? null : ToOwned(line)).ToList(),
            ["Names"] = Names.ToDictionary(name => name.Key.Text, name => name.Value?.Text),
        };

        LatticeOwnedValue ToOwned(PageLine line) => new(ofLine!) { ["Kind"] = line.Kind?.Text, ["Text"] = line.Text?.Text, ["Number"] = line.Number };
    }
}
