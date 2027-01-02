using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes.MovingSchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// A search with its conditions and its options, null for a lazy one, and what the model says of a state: EverySearch and
// IndexModel decide which keys match, so the probe is as right as they are.
internal sealed record MovingQuestion(MovingIndex Index, EverySearch Search, (MovingIndex Index, EverySearch Search)[] Conditions, LatticeFindOptions? Options)
{
    private static readonly IReadOnlyList<object?[]> None = [];

    public bool Reverse => Options is { Reverse: true };

    public static MovingQuestion Next(Random random, MovingEntities moving)
    {
        var maker = new EverySearchMaker(random, field => field.Pool);
        var index = MovingSchema.Indexes[random.Next(MovingSchema.Indexes.Count)];
        var conditions = Enumerable.Range(0, random.Next(5) switch { 0 => 2, 1 => 1, _ => 0 }).Select(_ => NextSearch(MovingSchema.Indexes[random.Next(MovingSchema.Indexes.Count)])).ToArray();
        LatticeFindOptions? options = random.Next(4) switch
        {
            0 => null,
            1 => new LatticeFindOptions { Reverse = random.Next(2) == 0 },
            _ => new LatticeFindOptions { Reverse = random.Next(2) == 0, Offset = random.Next(3) == 0 ? 0 : random.Next(40), Limit = random.Next(6) == 0 ? null : random.Next(1, 30) },
        };

        return new MovingQuestion(index, NextSearch(index).Search, conditions, options);

        // By a key that an entity had a moment ago, one that it keeps as often as another, by a range or by nothing.
        (MovingIndex Index, EverySearch Search) NextSearch(MovingIndex index)
        {
            var id = random.Next(3) == 0 ? random.Next(1, (2 * WriterCount) + 1) : random.Next(1, MovingEntities.Most + 1);
            var keys = moving.StateOf(id, moving.Done(id))?.KeysIn(index) ?? None;
            var form = random.Next(8);

            if (keys.Count == 0 || form == 0)
            {
                return (index, EverySearchMaker.Whole(index.Index));
            }

            var key = random.Next(2) == 0 ? keys[random.Next(keys.Count)] : keys.LastOrDefault(key => key.Any(IsKept)) ?? keys[^1];

            return (index, form switch
            {
                1 => new EverySearch(index.Index, [], null, [], new RangeEnd(key[0]!, Inclusive: random.Next(2) == 0), null),
                2 => new EverySearch(index.Index, [], null, [], null, new RangeEnd(key[0]!, Inclusive: random.Next(2) == 0)),
                _ => maker.Around(index.Index, key, random.Next(1, key.Length + 1)),
            });
        }
    }

    // The keys of the state that match, in the direction of the search, and none when a condition does not hold.
    public IReadOnlyList<object?[]> MatchesOf(MovingEntity? state)
    {
        if (state is null || Conditions.Any(condition => !state.KeysIn(condition.Index).Any(key => condition.Index.Index.Model.Matches(condition.Search.Asked, key))))
        {
            return None;
        }

        var matches = state.KeysIn(Index).Where(key => Index.Index.Model.Matches(Search.Asked, key));

        return Reverse ? [.. matches.Reverse()] : [.. matches];
    }

    // Below 0 when the first key comes earlier in the direction of the search.
    public int Compare(object?[] left, object?[] right) => Reverse ? Index.Index.Model.CompareKeys(right, left) : Index.Index.Model.CompareKeys(left, right);

    public override string ToString()
    {
        var conditions = Conditions.Length == 0 ? "" : $", where {string.Join(" and ", Conditions.Select(condition => condition.Search))}";
        var options = Options is null ? "step by step" : $"{(Reverse ? "in reverse, " : "")}after {Options.Offset}, at most {Options.Limit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "all"}";

        return $"{Search}{conditions}, {options}";
    }

    private static bool IsKept(object? value) => value is 60L or 61L or 62L || (value is string text && text.StartsWith("kept", StringComparison.OrdinalIgnoreCase));
}
