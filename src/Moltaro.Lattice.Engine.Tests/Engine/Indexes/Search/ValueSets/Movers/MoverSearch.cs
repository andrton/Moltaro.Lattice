using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Movers;

// A search of movers by one value of each part but the one of the set, all of the leading parts of an index, and by a range
// of numbers or none.
internal sealed record MoverSearch(string Index, MoverPartEnum[] Parts, object?[][] Values, int SetPlace, (long From, long To)? Numbers)
{
    private IndexModel Model { get; } = new([.. Parts.Select(part => part == MoverPartEnum.Tag ? IndexModel.WithoutCase : IndexModel.ByValue)]);

    private ModelSearch Asked { get; } = new(
        [.. Values.Select(values => new ModelSet(values))],
        Numbers is { From: var from } ? RangeEnd.Including(from) : null,
        Numbers is { To: var to } ? RangeEnd.Including(to) : null,
        Reverse: false);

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

    public bool Matches(MoverState state) => Model.Matches(Asked, KeyOf(state));

    // The order of the index over all its parts.
    public int Compare(MoverState left, MoverState right) => Model.CompareKeys(KeyOf(left), KeyOf(right));

    // Whether the search comes to the value of the set the one state has only after that of the other.
    public bool IsLater(MoverState state, MoverState than, bool reverse)
    {
        var order = Model.ComparePart(SetPlace, state[Parts[SetPlace]], than[Parts[SetPlace]]);

        return reverse ? order < 0 : order > 0;
    }

    public override string ToString() =>
        $"{Index} by {string.Join(" | ", Values.Select(values => $"[{string.Join(", ", values.Select(value => value ?? "null"))}]"))}{(Numbers is null ? "" : $" with numbers {Numbers}")}";

    private object?[] KeyOf(MoverState state) => [.. Parts.Select(part => state[part])];
}
