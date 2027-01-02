namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// Holds the answers of a node at rest to one question, with the conditions given, against a look at every page: by a lazy
// search, by a search in each direction, by a part of it and by a count.
internal static class PageAnswer
{
    // How many pages matched.
    public static int Expect(string where, ILatticeSet set, IReadOnlyCollection<Page> pages, PageQuestion question, PageQuestion[] conditions, Random random)
    {
        var what = $"{where}: {question}{string.Concat(conditions.Select(condition => $" and {condition}"))}";
        var index = set.Index(question.Index.Name);
        LatticeIndexCondition<LatticeRecord>[] others = [.. conditions.Select(condition => set.Index(condition.Index.Name).Condition(condition.Key()))];
        var keys = Matching(pages, question, conditions);

        var forward = IdsOf(index.Find(question.Key(), others));
        ExpectMatches($"{what}, step by step", question, keys, forward, isReverse: false);
        var backward = IdsOf(index.Find(question.Key(), new LatticeFindOptions { Reverse = true }, others).Items);
        ExpectMatches($"{what}, in reverse", question, keys, backward, isReverse: true);

        foreach (var (reverse, whole) in new[] { (false, forward), (true, backward) })
        {
            var (offset, limit) = (random.Next(whole.Count + 2), random.Next(1, whole.Count + 3));
            var page = index.Find(question.Key(), new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit }, others);
            var ids = IdsOf(page.Items);

            Assert.True(ids.SequenceEqual(whole.Skip(offset).Take(limit)),
                $"{what}, Reverse {reverse}, Offset {offset}, Limit {limit}: {string.Join(" ", ids)}, where the whole is {string.Join(" ", whole)}.");
            Assert.True(page.HasMore == offset + limit < whole.Count, $"{what}, Reverse {reverse}, Offset {offset}, Limit {limit} of {whole.Count}: HasMore is {page.HasMore}.");
        }

        var counted = others.Length == 0 ? index.Count(question.Key()) : index.Count(question.Key(), others);
        Assert.True(counted == keys.Count, $"{what}: counted {counted}, not {keys.Count}.");

        return keys.Count;
    }

    private static List<long> IdsOf(IEnumerable<LatticeRecord> records) => [.. records.Select(record => record.Get<long>("Id"))];

    // The keys by which each page that matches is found.
    private static Dictionary<long, List<object?[]>> Matching(IReadOnlyCollection<Page> pages, PageQuestion question, PageQuestion[] conditions)
    {
        var found = new Dictionary<long, List<object?[]>>();

        foreach (var page in pages)
        {
            List<object?[]> keys = [.. question.Index.KeysOf(page).Where(question.Matches)];

            if (keys.Count > 0 && Array.TrueForAll(conditions, condition => condition.Index.KeysOf(page).Any(condition.Matches)))
            {
                found.Add(page.Id, keys);
            }
        }

        return found;
    }

    // Each page that matches once, at the first of its keys in the direction of the search.
    private static void ExpectMatches(string what, PageQuestion question, Dictionary<long, List<object?[]>> keys, List<long> ids, bool isReverse)
    {
        var order = Comparer<object?[]>.Create(question.Index.Compare);
        var twice = ids.GroupBy(id => id).Where(same => same.Count() > 1).Select(same => same.Key).ToList();
        var missed = keys.Keys.Except(ids).ToList();
        var wrong = ids.Where(id => !keys.ContainsKey(id)).ToList();

        Assert.True(twice.Count + missed.Count + wrong.Count == 0,
            $"{what}: twice {string.Join(" ", twice)}; missed {string.Join(" ", missed.Select(id => $"{id} by ({string.Join("; ", keys[id][0])})"))}; no match {string.Join(" ", wrong)}.");

        List<object?[]> places = [.. ids.Select(id => isReverse ? keys[id].Max(order)! : keys[id].Min(order)!)];

        for (var place = 1; place < places.Count; place++)
        {
            var step = order.Compare(places[place - 1], places[place]);

            Assert.True(isReverse ? step >= 0 : step <= 0,
                $"{what}: {ids[place - 1]} by ({string.Join("; ", places[place - 1])}) comes before {ids[place]} by ({string.Join("; ", places[place])}).");
        }
    }
}
