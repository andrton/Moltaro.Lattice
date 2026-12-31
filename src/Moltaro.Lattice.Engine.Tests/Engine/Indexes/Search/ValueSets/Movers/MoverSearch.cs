using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Movers;

// A search of movers, or a condition of one: by one value of each part but the one of the set, if there is one, all of the
// leading parts of an index or none of them, and by a range of numbers or none.
internal sealed record MoverSearch(string Index, MoverPartEnum[] Parts, object?[][] Values, int? SetPlace, (long From, long To)? Numbers)
{
    public IReadOnlyList<MoverSearch> Conditions { get; init; } = [];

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

    // Finds what matches the key and every condition.
    public IEnumerable<Mover> Find(EngineDatabase node) =>
        Conditions.Count == 0 ? IndexOn(node).Find(Key()) : IndexOn(node).Find(Key(), ConditionsOn(node));

    public LatticeFindResult<Mover> Find(EngineDatabase node, LatticeFindOptions options) =>
        Conditions.Count == 0 ? IndexOn(node).Find(Key(), options) : IndexOn(node).Find(Key(), options, ConditionsOn(node));

    public LatticeIndexCondition<Mover>[] ConditionsOn(EngineDatabase node) =>
        [.. Conditions.Select(condition => condition.IndexOn(node).Condition(condition.Key()))];

    public bool Matches(MoverState state) => Model.Matches(Asked, KeyOf(state)) && Conditions.All(condition => condition.Matches(state));

    // The order of the index over all its parts.
    public int Compare(MoverState left, MoverState right) => Model.CompareKeys(KeyOf(left), KeyOf(right));

    // Whether the search comes to the value of the set the one state has only after that of the other. Without a set it is
    // at one key from its beginning to its end.
    public bool IsLater(MoverState state, MoverState than, bool reverse)
    {
        if (SetPlace is not { } set)
        {
            return false;
        }

        var order = Model.ComparePart(set, state[Parts[set]], than[Parts[set]]);

        return reverse ? order < 0 : order > 0;
    }

    public override string ToString() =>
        $"{Index} by {string.Join(" | ", Values.Select(values => $"[{string.Join(", ", values.Select(value => value ?? "null"))}]"))}{(Numbers is null ? "" : $" with numbers {Numbers}")}{string.Concat(Conditions.Select(condition => $" and {condition}"))}";

    private ILatticeIndex<Mover> IndexOn(EngineDatabase node) => node.Set<Mover>().Index(Index);

    private object?[] KeyOf(MoverState state) => [.. Parts.Select(part => state[part])];
}
