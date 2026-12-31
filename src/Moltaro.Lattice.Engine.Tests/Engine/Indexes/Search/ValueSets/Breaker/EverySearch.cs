using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// A search of the model: values for the first fields of the index, a set for the one after them, or no set, then values
// again and a range. The matches come from a plain filter over the rows, and the key is made of other spellings of the values.
internal sealed record EverySearch(EveryIndex Index, object?[] Before, object?[]? Set, object?[] After, (object Value, bool Inclusive)? From, (object Value, bool Inclusive)? To)
{
    private int RangePlace => Before.Length + (Set is null ? 0 : 1) + After.Length;

    public bool Matches(EveryRow row)
    {
        for (var place = 0; place < Before.Length; place++)
        {
            if (Compare(place, row, Before[place]) != 0)
            {
                return false;
            }
        }

        if (Set is not null && !Set.Any(value => Compare(Before.Length, row, value) == 0))
        {
            return false;
        }

        for (var place = 0; place < After.Length; place++)
        {
            if (Compare(Before.Length + 1 + place, row, After[place]) != 0)
            {
                return false;
            }
        }

        return IsInRange(row);
    }

    // The order of the index, in which two rows of equal values have no order.
    public int Compare(EveryRow left, EveryRow right) =>
        Index.Fields.Select(field => field.Compare(left[field], right[field])).FirstOrDefault(order => order != 0);

    // The value of the row in the field of the set.
    public object? OfSet(EveryRow row) => row[Index.Fields[Before.Length]];

    // The distinct values of the set, in the order of the index.
    public IReadOnlyList<object?> Distinct()
    {
        var field = Index.Fields[Before.Length];
        var distinct = new List<object?>();

        foreach (var value in Set!.Order(Comparer<object?>.Create(field.Compare)))
        {
            if (distinct.Count == 0 || field.Compare(distinct[^1], value) != 0)
            {
                distinct.Add(value);
            }
        }

        return distinct;
    }

    // The search by one value in the place of the set.
    public EverySearch For(object? value) => new(Index, [.. Before, value, .. After], null, [], From, To);

    public IndexKey Key(Random random)
    {
        IndexKey key;
        var place = Before.Length;

        if (Before.Length == 0)
        {
            key = Set is null ? IndexKey.All : IndexKey.In<object?>([.. Set.Select(value => Spell(0, value, random))]);
        }
        else
        {
            var first = Math.Min(Before.Length, random.Next(1, 5));
            object?[] given = [.. Before.Select((value, at) => Spell(at, value, random))];

            key = first switch
            {
                1 => IndexKey.Equal(given[0]),
                2 => IndexKey.Equal(given[0], given[1]),
                3 => IndexKey.Equal(given[0], given[1], given[2]),
                _ => IndexKey.Equal(given[0], given[1], given[2], given[3]),
            };

            foreach (var value in given.Skip(first))
            {
                key = key.ThenEqual(value);
            }

            if (Set is not null)
            {
                key = key.ThenIn<object?>([.. Set.Select(value => Spell(place, value, random))]);
            }
        }

        for (var at = 0; at < After.Length; at++)
        {
            key = key.ThenEqual(Spell(place + 1 + at, After[at], random));
        }

        return From is null && To is null ? key : key.Range(Bound(From, random), Bound(To, random));
    }

    public override string ToString()
    {
        var places = Before.Select(Show).ToList();

        if (Set is not null)
        {
            places.Add($"in [{string.Join(", ", Set.Select(Show))}]");
        }

        places.AddRange(After.Select(Show));

        return $"{Index} by ({string.Join(" | ", places)}){(From is null && To is null ? "" : $" from {Show(From)} to {Show(To)}")}";
    }

    public static string Show(object? value) => value switch
    {
        null => "null",
        string text => text.Length > 12 ? $"\"{text[..4]}..{text[^2..]}\" of {text.Length}" : $"\"{text}\"",
        (object bound, bool inclusive) => $"{Show(bound)} {(inclusive ? "inclusive" : "exclusive")}",
        _ => FormattableString.Invariant($"{value}"),
    };

    private int Compare(int place, EveryRow row, object? value) => Index.Fields[place].Compare(row[Index.Fields[place]], value);

    private object? Spell(int place, object? value, Random random) => value is null ? null : Index.Fields[place].Respell(value, random);

    private IndexBound? Bound((object Value, bool Inclusive)? end, Random random)
    {
        if (end is not { } given)
        {
            return null;
        }

        var value = Spell(RangePlace, given.Value, random)!;

        return given.Inclusive ? IndexBound.Inclusive(value) : IndexBound.Exclusive(value);
    }

    // No range holds a null.
    private bool IsInRange(EveryRow row)
    {
        if (From is null && To is null)
        {
            return true;
        }

        if (row[Index.Fields[RangePlace]] is null)
        {
            return false;
        }

        var from = From is { } low ? Compare(RangePlace, row, low.Value) : 1;
        var to = To is { } high ? Compare(RangePlace, row, high.Value) : -1;

        return (from > 0 || (from == 0 && From!.Value.Inclusive)) && (to < 0 || (to == 0 && To!.Value.Inclusive));
    }
}
