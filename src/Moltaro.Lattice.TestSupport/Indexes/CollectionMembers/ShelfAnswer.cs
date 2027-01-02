using System.Globalization;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// Holds the answers of a node to one search of its shelves, with the conditions given or none, against the model (IndexModel):
// by name and through a class, one by one and in pages, in both directions, and counted.
internal static class ShelfAnswer
{
    // How many shelves the conditions leave, and how many they reject.
    public static (int Kept, int Rejected) Expect(ILatticeDatabase node, string where, ShelfAccess access, IReadOnlyList<ShelfRow> shelves, ShelfSearch search,
        Random random, params IReadOnlyList<ShelfSearch> conditions)
    {
        var what = $"{where}: {search}{string.Concat(conditions.Select(condition => $" and {condition}"))}";
        var kept = shelves.Where(shelf => conditions.All(condition => condition.Matches(shelf))).ToList();

        foreach (var reverse in new[] { false, true })
        {
            var expected = search.Answer(kept, reverse);

            if (!reverse)
            {
                ExpectOneByOne($"{what} through a class", access.Find);
                ExpectOneByOne($"{what} by name", ShelfAccess.FindByName);
            }

            foreach (var (offset, limit) in Pages(expected.Count, random))
            {
                var page = $"{what}{(reverse ? " in reverse" : "")} with the limit {limit?.ToString(CultureInfo.InvariantCulture) ?? "none"}";

                ExpectPage($"{page} through a class", access.Find);
                ExpectPage($"{page} by name", ShelfAccess.FindByName);

                void ExpectPage(string form, Find find)
                {
                    var (ids, hasMore) = find(node, new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit }, search.Ask(random), Asked());
                    var hasRest = limit is { } most && offset + most < expected.Count;

                    search.Index.Index.Model.ExpectPage(form, expected, offset, limit, EntriesOf(form, ids));
                    IndexModel.Check(hasMore == hasRest, () => $"{form} after {offset}: HasMore is {hasMore}, of {expected.Count} that match.");
                }
            }

            void ExpectOneByOne(string form, Find find) =>
                search.Index.Index.Model.Expect(form, expected, EntriesOf(form, find(node, null, search.Ask(random), Asked()).Ids));

            // Each shelf found, with the key it has to stand at.
            List<ModelEntry> EntriesOf(string form, IEnumerable<long> ids)
            {
                var byId = expected.ToDictionary(entry => entry.Id);
                var found = new List<ModelEntry>();

                foreach (var id in ids)
                {
                    IndexModel.Check(byId.ContainsKey(id), () => $"{form} found {shelves.FirstOrDefault(shelf => shelf.Id == id)?.ToString() ?? $"{id}, which is not stored"}, and it does not match.");
                    found.Add(byId[id]);
                }

                return found;
            }
        }

        var matches = search.Answer(shelves, reverse: false).Count;
        var left = search.Answer(kept, reverse: false).Count;

        if (BeginningsAndCounts.AreBuilt)
        {
            var counted = (access.Count(node, search.Ask(random), Asked()), ShelfAccess.CountByName(node, search.Ask(random), Asked()));

            IndexModel.Check(counted == (left, left), () => $"{what}: counted {counted.Item1} and by name {counted.Item2}, not {left}.");
        }

        return (left, matches - left);

        (string, IndexKey)[] Asked() => [.. conditions.Select(condition => condition.Ask(random))];
    }

    // The whole answer, both sides of its end, and a page inside it.
    private static IEnumerable<(int Offset, int? Limit)> Pages(int count, Random random)
    {
        yield return (0, null);
        yield return (0, count + 1);
        yield return (count, 1);

        if (count == 0)
        {
            yield break;
        }

        var offset = random.Next(count);

        yield return (0, count);
        yield return (count - 1, 1);
        yield return (offset, null);
        yield return (offset, random.Next(1, count + 1));
    }

    private delegate (List<long> Ids, bool HasMore) Find(ILatticeDatabase database, LatticeFindOptions? options, (string Index, IndexKey Key) search,
        IReadOnlyList<(string Index, IndexKey Key)> conditions);
}
