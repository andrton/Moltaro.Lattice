using System.Globalization;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting.Probes;

// Counts on one node by one random key after the other, and searches by the same key, and holds each answer between the entities
// that kept a matching value or word all the time and those that had one at some time. The states an entity can have had go from
// the one that was written before the call, or that a read of a child found, to the last one begun after it. A refusal that the
// probe expects is counted, and any other one fails it.
internal sealed class CountingReader(CountedEntities entities, EngineDatabase node, string name, bool isMaster, Func<LatticeException, bool> isExpected, Random random)
{
    private readonly ILatticeSet _set = node.Set(CountedSchema.EntityType);

    // The newest version of each entity that this reader has met on its node.
    private readonly int[] _met = new int[entities.Count];

    private volatile string _asked = "nothing yet";

    public string Name => name;

    public string At => $"{name} asks for {_asked}";

    public int Answers { get; private set; }

    public int Refused { get; private set; }

    // The entities that had to be counted, and those that a writer changed during a count.
    public long Promised { get; private set; }

    public long Changed { get; private set; }

    public void Ask()
    {
        var search = CountedSearch.Next(random, entities);
        CountedSearch[] conditions = [.. Enumerable.Range(0, Math.Max(0, random.Next(5) - 2)).Select(_ => CountedSearch.Next(random, entities))];
        var what = $"{search}{string.Concat(conditions.Select(condition => $" and {condition}"))}";
        _asked = what;

        try
        {
            var index = _set.Index(search.Index);
            LatticeIndexCondition<LatticeRecord>[] others = [.. conditions.Select(condition => _set.Index(condition.Index).Condition(condition.Key(random)))];

            // Several counts between two looks at the versions, which take longer than a count.
            var least = Least();
            int[] counts = [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => index.Count(search.Key(random), others))];
            var between = Bounds(search, conditions, least, entities.Begun());

            foreach (var counted in counts)
            {
                ExpectBetween($"{name}, {what}: counted {counted}", counted, null, between);

                // Each value of a unique index counts one entity at most, whatever moves meanwhile.
                Assert.True(search is not { Index: "ByCode", End: CountedEndEnum.Values } || counted <= search.Texts.Length, $"{name}, {what}: counted {counted} by {search.Texts.Length} values of a unique index.");
            }

            if (random.Next(2) == 0)
            {
                least = Least();
                List<int> found = [.. index.Find(search.Key(random), others).Select(IdOf)];
                var bounds = Bounds(search, conditions, least, entities.Begun());
                ExpectBetween($"{name}, {what}: found {found.Count}", found.Count, found, bounds);
                Assert.True(found.Distinct().Count() == found.Count, $"{name}, {what}: found one twice among {string.Join(" ", found)}.");
            }

            Answers++;
        }
        catch (LatticeException refusal) when (isExpected(refusal))
        {
            Refused++;
        }
    }

    private static int IdOf(LatticeRecord record) => int.Parse(record.Get<string>("Key")!.AsSpan("entity ".Length, 5), CultureInfo.InvariantCulture);

    private int[] Least()
    {
        if (isMaster)
        {
            return entities.Done();
        }

        for (var id = 0; id < entities.Count; id++)
        {
            if (_set.TryView(CountedSchema.KeyOf(id, 0), view => view["Version"].Get<int>(), out var version))
            {
                Assert.True(version >= _met[id], $"{name}: a read of {id} found its version {version} after {_met[id]}.");
                _met[id] = version;
            }
        }

        return [.. _met];
    }

    // The ids that had to come, and how many more could.
    private (HashSet<int> Promised, HashSet<int> Possible) Bounds(CountedSearch search, CountedSearch[] conditions, int[] least, int[] newest)
    {
        var (promised, possible) = (new HashSet<int>(), new HashSet<int>());

        for (var id = 0; id < entities.Count; id++)
        {
            List<string>? kept = null;
            var canCome = false;

            for (var version = least[id]; version <= newest[id]; version++)
            {
                if (entities.StateOf(id, version) is not { } state)
                {
                    // Too long ago: it may have come, and nothing is promised.
                    kept = [];
                    canCome = true;

                    break;
                }

                List<string> matches = Array.TrueForAll(conditions, condition => condition.MatchesOf(state).Count > 0) ? search.MatchesOf(state) : [];
                canCome |= matches.Count > 0;
                kept = kept is null ? matches : [.. kept.Intersect(matches)];
            }

            if (canCome)
            {
                possible.Add(id);
            }

            if (kept is { Count: > 0 })
            {
                promised.Add(id);
            }

            Changed += newest[id] > least[id] ? 1 : 0;
        }

        Promised += promised.Count;

        return (promised, possible);
    }

    private static void ExpectBetween(string what, int count, List<int>? found, (HashSet<int> Promised, HashSet<int> Possible) bounds)
    {
        Assert.True(count >= bounds.Promised.Count && count <= bounds.Possible.Count, $"{what}, where {bounds.Promised.Count} matched all the time and {bounds.Possible.Count} at some time.");

        if (found is not null)
        {
            Assert.True(bounds.Promised.IsSubsetOf(found), $"{what}, and not {string.Join(" ", bounds.Promised.Except(found))}, which matched all the time.");
            Assert.True(bounds.Possible.IsSupersetOf(found), $"{what}, and among them {string.Join(" ", found.Except(bounds.Possible))}, which never matched.");
        }
    }
}
