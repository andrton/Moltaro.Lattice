using Moltaro.Lattice.Access;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Indexes.EveryType;

// Holds the answers of a node to one search of the model, with the conditions given or none, against a plain filter over the
// rows, in every form of Find and by Count, and a set against the searches by each of its values, one after the other. Rows of equal
// values must come in one order in all of them: the contract states none, but the entries have one
// (docs/design/ordered-index.md, "Entries and their order" and "A set of values").
internal static class EveryAnswer
{
    // How many different values of the set have matches.
    public static int Expect<TKey>(ILatticeDatabase node, string where, IReadOnlyList<EveryRow> known, EverySearch search, Random random,
        params IReadOnlyList<EverySearch> conditions)
        where TKey : notnull
    {
        var byClass = node.Set<EveryEntity<TKey>>().Index(search.Index.Name);
        var byName = node.Set("Every").Index(search.Index.Name);
        LatticeIndexCondition<EveryEntity<TKey>>[] others = [.. conditions.Select(other => node.Set<EveryEntity<TKey>>().Index(other.Index.Name).Condition(other.Key(random)))];
        LatticeIndexCondition<LatticeRecord>[] othersByName = [.. conditions.Select(other => node.Set("Every").Index(other.Index.Name).Condition(other.Key(random)))];
        var rows = known.ToDictionary(row => row.Id);
        var expected = known.Where(row => search.Matches(row) && conditions.All(other => other.Matches(row))).Select(row => row.Id).ToHashSet();
        var what = $"{where}: {search}{string.Concat(conditions.Select(other => $" and {other}"))}";

        List<object> found = [.. Find(byClass, search.Key(random), others).Select(entity => (object)entity.Id)];

        ExpectMatches(what, search, rows, expected, found);
        ExpectSame($"{what} by name", found, Find(byName, search.Key(random), othersByName).Select(record => record["Id"]!));

        if (BeginningsAndCounts.AreBuilt)
        {
            var counted = (Count(byClass, search.Key(random), others), Count(byName, search.Key(random), othersByName));

            Assert.True((expected.Count, expected.Count) == counted, $"{what}: counted {counted.Item1} and by name {counted.Item2}, not {expected.Count}.");
        }

        var values = 0;

        if (search.Set is not null)
        {
            var singles = search.Distinct().Select(value => Find(byClass, search.For(value).Key(random), others).Select(entity => (object)entity.Id).ToList()).ToList();

            values = singles.Count(single => single.Count > 0);
            ExpectSame($"{what} against the searches by each value", singles.SelectMany(single => single), found);
        }

        foreach (var reverse in new[] { false, true })
        {
            List<object> all = [.. reverse ? Enumerable.Reverse(found) : found];

            foreach (var (offset, limit) in Pages(random, search, rows, all))
            {
                var options = new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit };
                var page = all.Skip(offset).Take(limit ?? all.Count).ToList();
                var hasMore = limit is { } most && offset + most < all.Count;
                var form = $"{what}{(reverse ? " in reverse" : "")}, Offset {offset}, Limit {limit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}";
                var ofClass = Find(byClass, search.Key(random), options, others);
                var ofName = Find(byName, search.Key(random), options, othersByName);

                ExpectSame(form, page, ofClass.Items.Select(entity => (object)entity.Id));
                ExpectSame($"{form} by name", page, ofName.Items.Select(record => record["Id"]!));
                Assert.True((hasMore, hasMore) == (ofClass.HasMore, ofName.HasMore), $"{form}: HasMore is {ofClass.HasMore} and by name {ofName.HasMore}, not {hasMore}.");
            }
        }

        return values;
    }

    // Without conditions by the forms that take none.
    public static IEnumerable<TEntity> Find<TEntity>(ILatticeIndex<TEntity> index, IndexKey key, LatticeIndexCondition<TEntity>[] conditions)
        where TEntity : class => conditions.Length == 0 ? index.Find(key) : index.Find(key, conditions);

    public static LatticeFindResult<TEntity> Find<TEntity>(ILatticeIndex<TEntity> index, IndexKey key, LatticeFindOptions options, LatticeIndexCondition<TEntity>[] conditions)
        where TEntity : class => conditions.Length == 0 ? index.Find(key, options) : index.Find(key, options, conditions);

    public static int Count<TEntity>(ILatticeIndex<TEntity> index, IndexKey key, LatticeIndexCondition<TEntity>[] conditions)
        where TEntity : class => conditions.Length == 0 ? index.Count(key) : index.Count(key, conditions);

    // The whole answer, its ends, and the borders of two values with one place before and after them.
    private static IEnumerable<(int Offset, int? Limit)> Pages(Random random, EverySearch search, Dictionary<object, EveryRow> rows, List<object> all)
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
        yield return (all.Count / 2, 1);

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

        var border = borders[random.Next(borders.Count)];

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
        ids.Count == 0 ? "none" : string.Join("; ", ids.Take(4).Select(id => $"{id} ({string.Join(" | ", search.Index.Fields.Select(field => ModelEntry.Show(rows[id][field])))})"));
}
