using Moltaro.Lattice.Tests.Indexes.Walk;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// One search by a set of values through an index of WalkSchema: the index, by the number of its parts; the values
// of the fields before the set; the set; the values of the fields after it; and a range on the field after those,
// either end open, or none. Key makes the IndexKey, Answer the matches of the rows by the rules of the order.
internal sealed record SetSearch(int Parts, object?[] Before, object?[] Set, object?[] After, RangeEnd? From = null, RangeEnd? To = null)
{
    private bool HasRange => From is not null || To is not null;

    public string Index => WalkSchema.Indexes[Parts - 1];

    public IndexModel Model => new WalkShape(Parts, 0, null, null, null, Reverse: false).Model;

    public IndexKey Key()
    {
        var key = Before.Length == 0 ? IndexKey.In<int?>([.. Set.Cast<int?>()]) : IndexKey.Equal((int?)Before[0]);

        for (var place = 1; place < Before.Length; place++)
        {
            key = ThenEqual(key, place, Before[place]);
        }

        if (Before.Length > 0)
        {
            key = ThenIn(key, Before.Length, Set);
        }

        for (var place = 0; place < After.Length; place++)
        {
            key = ThenEqual(key, Before.Length + 1 + place, After[place]);
        }

        return HasRange ? key.Range(From?.Bound(), To?.Bound()) : key;
    }

    public List<ModelEntry> Answer(IEnumerable<Row> rows, bool reverse)
    {
        var matches = rows.Select(row => row.Entry()).Where(Matches).ToList();

        matches.Sort((left, right) => Model.CompareKeys(left.Key, right.Key));

        if (reverse)
        {
            matches.Reverse();
        }

        return matches;
    }

    public static ModelEntry EntryOf(Row row) => row.Entry();

    public static ModelEntry EntryOf(LatticeRecord record) =>
        new(record.Get<long>("Id"), [record["A"], record["B"], record["C"], record["D"]]);

    public override string ToString() =>
        $"{Index}({string.Join(", ", [.. Before.Select(ModelEntry.Show), $"in [{string.Join(", ", Set.Select(ModelEntry.Show))}]", .. After.Select(ModelEntry.Show)])}){(HasRange ? $" from {From} to {To}" : "")}";

    private bool Matches(ModelEntry entry)
    {
        var place = Before.Length;
        var next = place + 1 + After.Length;

        return Before.Index().All(value => Model.ComparePart(value.Index, value.Item, entry.Key[value.Index]) == 0)
            && Set.Any(value => Model.ComparePart(place, value, entry.Key[place]) == 0)
            && After.Index().All(value => Model.ComparePart(place + 1 + value.Index, value.Item, entry.Key[place + 1 + value.Index]) == 0)
            && (!HasRange || InRange(next, entry.Key[next]));
    }

    // No range holds a null.
    private bool InRange(int part, object? value)
    {
        if (value is null)
        {
            return false;
        }

        var fromSide = From is null ? 1 : Model.ComparePart(part, value, From.Value);
        var toSide = To is null ? -1 : Model.ComparePart(part, value, To.Value);

        return (fromSide > 0 || (fromSide == 0 && From!.Inclusive)) && (toSide < 0 || (toSide == 0 && To!.Inclusive));
    }

    // The fields of Row: A an Int32, B and D a String, C an Int64.
    private static IndexKey ThenEqual(IndexKey key, int place, object? value) =>
        place == 2 ? key.ThenEqual((long?)value) : key.ThenEqual((string?)value);

    private static IndexKey ThenIn(IndexKey key, int place, object?[] values) =>
        place == 2 ? key.ThenIn<long?>([.. values.Cast<long?>()]) : key.ThenIn<string?>([.. values.Cast<string?>()]);
}
