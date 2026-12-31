using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// A search of movers by one value of each part but the one of the set, all of the leading parts of an index, and by a range
// of numbers or none.
internal sealed record MoverSearch(string Index, MoverPartEnum[] Parts, object?[][] Values, int SetPlace, (long From, long To)? Numbers)
{
    public IndexKey Key()
    {
        var key = Index == "ByWide" ? MoverSchema.Constants : IndexKey.All;
        var isFirst = Index != "ByWide";

        for (var place = 0; place < Values.Length; place++)
        {
            if (place == SetPlace)
            {
                key = key.ThenIn<object?>(Values[place]);
            }
            else
            {
                key = isFirst ? IndexKey.Equal(Values[place][0]) : key.ThenEqual(Values[place][0]);
            }

            isFirst = false;
        }

        return Numbers is { } numbers ? key.Range(IndexBound.Inclusive(numbers.From), IndexBound.Inclusive(numbers.To)) : key;
    }

    public bool Matches(MoverState state) =>
        Values.Index().All(part => part.Item.Any(value => Compare(state[Parts[part.Index]], Upper(value)) == 0))
        && (Numbers is not { } numbers || (state.Number >= numbers.From && state.Number <= numbers.To));

    // The order of the index over all its parts, a null last.
    public int Compare(MoverState left, MoverState right) =>
        Parts.Select(part => Compare(left[part], right[part])).FirstOrDefault(order => order != 0);

    // Whether the search comes to the value of the set the one state has only after that of the other.
    public bool IsLater(MoverState state, MoverState than, bool reverse) =>
        (reverse ? Compare(than[Parts[SetPlace]], state[Parts[SetPlace]]) : Compare(state[Parts[SetPlace]], than[Parts[SetPlace]])) > 0;

    public override string ToString() =>
        $"{Index} by {string.Join(" | ", Values.Select(values => $"[{string.Join(", ", values.Select(value => value ?? "null"))}]"))}{(Numbers is null ? "" : $" with numbers {Numbers}")}";

    private static object? Upper(object? value) => value is string text ? text.ToUpperInvariant() : value;

    private static int Compare(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return (left is null).CompareTo(right is null);
        }

        return left is string text ? string.CompareOrdinal(text, (string)right) : Convert.ToInt64(left, null).CompareTo(Convert.ToInt64(right, null));
    }
}
