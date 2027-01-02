namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries.Probes;

// The few values of the members of EqualSpellingsProbes: the spellings of a group are one value by the order of the type and
// differ in their bytes.
internal static class Spellings
{
    // In UTF-8 the one case has 64 bytes, which an entry of an index holds itself, and the other 96, which it refers to.
    private static readonly string[] TwoLengths = [new('\u023A', 32), new('\u2C65', 32), new string('\u023A', 31) + '\u2C65'];

    private static readonly string[] Long = [new('s', 100), new('S', 100), new string('s', 99) + 'S'];

    private static readonly string[] Short = ["steel", "STEEL", "Steel"];

    private static readonly DateTimeOffset Noon = new(2026, 5, 4, 12, 0, 0, TimeSpan.Zero);

    public static object[][] Of(string type) => type switch
    {
        "Folded" or "Region" => [TwoLengths, Long, Short, [""]],
        "Exact" => [[new string('s', 100), new string('s', 100)], ["steel"], [""]],
        "Depot" =>
        [
            [.. TwoLengths.Select(name => PrimaryKey.Create(name, 1))],
            [.. Long.Select(name => PrimaryKey.Create(name, 1))],
            [.. Short.Select(name => PrimaryKey.Create(name, 1))],
            [.. Short.Select(name => PrimaryKey.Create(name, 2))],
        ],
        "Decimal" => [[1m, 1.0m, 1.00m], [0m, 0.000m, new decimal(0, 0, 0, isNegative: true, scale: 1)], [-7.5m, -7.50m]],
        "Float64" => [[0.0, -0.0], [double.NaN, BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0001)], [1.5]],
        "DateTimeOffset" => [[Noon, Noon.ToOffset(TimeSpan.FromHours(3)), Noon.ToOffset(TimeSpan.FromHours(-5))], [Noon.AddTicks(1)]],
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "It has no spellings."),
    };
}
