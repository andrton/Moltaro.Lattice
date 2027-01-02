namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// A Shelf as the model holds it, its members as values of no type of their own: a null collection is absent, a null line an
// absent member.
internal sealed record ShelfRow(long Id)
{
    public int Row { get; init; }

    public string? Note { get; init; }

    public object?[]? Elements { get; init; }

    public object?[] Members { get; init; } = [];

    public (object Key, int Number)[] Keyed { get; init; } = [];

    public (int Key, object? Value)[] Values { get; init; } = [];

    public ShelfRowLine?[] Lines { get; init; } = [];

    public (int Key, ShelfRowLine Line)[]? Box { get; init; }

    public override string ToString() =>
        $"{Id}: row {Row}, note {ModelEntry.Show(Note)}, elements {Show(Elements)}, members {Show(Members)}, keyed {Show(Keyed.Select(entry => entry.Key))}, values {Show(Values.Select(entry => entry.Value))}, {Lines.Length} lines, {Box?.Length} in the box";

    private static string Show(IEnumerable<object?>? values) => values is null ? "absent" : $"[{string.Join(", ", values.Select(ModelEntry.Show))}]";
}
