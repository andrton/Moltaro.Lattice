using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// Holds the answers of a node to one search of the model against a plain filter over the rows, in every form of Find, and a
// set against the searches by each of its values, one after the other. Rows of equal values have no order the contract
// states, so those are compared as the searches by one value give them.
internal static class EveryAnswer
{
    // How many different values of the set have matches.
    public static int Expect<TKey>(ILatticeDatabase node, string nodeName, EveryData<TKey> data, EverySearch search)
        where TKey : notnull
    {
        var random = data.Random;
        var byClass = node.Set<EveryType<TKey>>().Index(search.Index.Name);
        var byName = node.Set("Every").Index(search.Index.Name);
        var rows = data.Rows.ToDictionary(row => row.Id);
        var expected = data.Rows.Where(search.Matches).Select(row => row.Id).ToHashSet();
        var what = $"Seed {data.Seed}, {data.Encoding}, on the {nodeName}: {search}";

        List<object> found = [.. byClass.Find(search.Key(random)).Select(entity => (object)entity.Id)];

        ExpectMatches(what, search, rows, expected, found);
        ExpectSame($"{what} by name", found, byName.Find(search.Key(random)).Select(record => record["Id"]!));

        var values = 0;

        if (search.Set is not null)
        {
            var singles = search.Distinct().Select(value => byClass.Find(search.For(value).Key(random)).Select(entity => (object)entity.Id).ToList()).ToList();

            values = singles.Count(single => single.Count > 0);
            ExpectSame($"{what} against the searches by each value", singles.SelectMany(single => single), found);
        }

        foreach (var reverse in new[] { false, true })
        {
            List<object> all = [.. reverse ? Enumerable.Reverse(found) : found];

            foreach (var (offset, limit) in Pages(data, search, rows, all))
            {
                var options = new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit };
                var page = all.Skip(offset).Take(limit ?? all.Count).ToList();
                var hasMore = limit is { } most && offset + most < all.Count;
                var form = $"{what}{(reverse ? " in reverse" : "")}, Offset {offset}, Limit {limit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}";
                var ofClass = byClass.Find(search.Key(random), options);
                var ofName = byName.Find(search.Key(random), options);

                ExpectSame(form, page, ofClass.Items.Select(entity => (object)entity.Id));
                ExpectSame($"{form} by name", page, ofName.Items.Select(record => record["Id"]!));
                Assert.True((hasMore, hasMore) == (ofClass.HasMore, ofName.HasMore), $"{form}: HasMore is {ofClass.HasMore} and by name {ofName.HasMore}, not {hasMore}.");
            }
        }

        return values;
    }

    // The whole answer, its ends, and the borders of two values with one place before and after them.
    private static IEnumerable<(int Offset, int? Limit)> Pages<TKey>(EveryData<TKey> data, EverySearch search, Dictionary<object, EveryRow> rows, List<object> all)
        where TKey : notnull
    {
        yield return (0, null);
        yield return (0, all.Count + 1);

        if (all.Count == 0)
        {
            yield return (1, 1);
            yield break;
        }

        yield return (0, all.Count);
        yield return (all.Count - 1, 1);
        yield return (all.Count, 1);

        if (search.Set is null)
        {
            yield break;
        }

        var borders = Enumerable.Range(1, all.Count - 1)
            .Where(place => search.Index.Fields[search.Before.Length].Compare(search.OfSet(rows[all[place - 1]]), search.OfSet(rows[all[place]])) != 0).ToList();

        if (borders.Count == 0)
        {
            yield break;
        }

        var border = borders[data.Random.Next(borders.Count)];

        yield return (0, border);
        yield return (border, 1);
        yield return (border - 1, 1);
        yield return (border - 1, 2);
        yield return (border + 1, null);
        yield return (0, border + 1);
    }

    private static void ExpectMatches(string what, EverySearch search, Dictionary<object, EveryRow> rows, HashSet<object> expected, List<object> found)
    {
        var twice = found.GroupBy(id => id).Where(same => same.Count() > 1).Select(same => same.Key).ToList();
        var missed = expected.Except(found).ToList();
        var wrong = found.Where(id => !expected.Contains(id)).ToList();

        Assert.True(twice.Count + missed.Count + wrong.Count == 0,
            $"{what}: twice {Show(search, rows, twice)}; missed {Show(search, rows, missed)}; no match {Show(search, rows, wrong)}.");

        for (var place = 1; place < found.Count; place++)
        {
            Assert.True(search.Compare(rows[found[place - 1]], rows[found[place]]) <= 0,
                $"{what}: out of order at {place}: {Show(search, rows, [found[place - 1], found[place]])}.");
        }
    }

    private static void ExpectSame(string what, IEnumerable<object> expected, IEnumerable<object> actual)
    {
        List<object> one = [.. expected];
        List<object> other = [.. actual];

        Assert.True(one.SequenceEqual(other), $"{what}: expected [{string.Join(", ", one)}], found [{string.Join(", ", other)}].");
    }

    private static string Show(EverySearch search, Dictionary<object, EveryRow> rows, List<object> ids) =>
        ids.Count == 0 ? "none" : string.Join("; ", ids.Take(4).Select(id => $"{id} ({string.Join(" | ", search.Index.Fields.Select(field => EverySearch.Show(rows[id][field])))})"));
}
