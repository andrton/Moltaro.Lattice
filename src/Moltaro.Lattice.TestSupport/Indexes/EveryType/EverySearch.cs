using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.TestSupport.Indexes.EveryType;

// A search of the model: values for the first fields of the index, a set for the one after them, or no set, then values
// again and a range or the beginning of a text. The matches come from the model of the index, and the key is made of other
// spellings of the values.
internal sealed record EverySearch(EveryIndex Index, object?[] Before, object?[]? Set, object?[] After, RangeEnd? From, RangeEnd? To, string? Beginning = null)
{
    public ModelSearch Asked { get; } = new(Set is null ? [.. Before, .. After] : [.. Before, new ModelSet(Set), .. After], From, To, Reverse: false, Beginning);

    public bool Matches(EveryRow row) => Index.Model.Matches(Asked, Index.KeyOf(row));

    // The order of the index, in which two rows of equal values have no order.
    public int Compare(EveryRow left, EveryRow right) => Index.Model.CompareKeys(Index.KeyOf(left), Index.KeyOf(right));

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
    public EverySearch For(object? value) => new(Index, [.. Before, value, .. After], null, [], From, To, Beginning);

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

        if (Beginning is not null)
        {
            var beginning = (string)Spell(Asked.Leading.Count, Beginning, random)!;

            return Asked.Leading.Count == 0 ? IndexKey.StartsWith(beginning) : key.ThenStartsWith(beginning);
        }

        return From is null && To is null ? key : key.Range(Bound(From, random), Bound(To, random));
    }

    public override string ToString() => $"{Index} by {Asked}";

    private object? Spell(int place, object? value, Random random) => value is null ? null : Index.Fields[place].Respell(value, random);

    private IndexBound? Bound(RangeEnd? end, Random random)
    {
        if (end is null)
        {
            return null;
        }

        var value = Spell(Asked.Leading.Count, end.Value, random)!;

        return end.Inclusive ? IndexBound.Inclusive(value) : IndexBound.Exclusive(value);
    }
}
