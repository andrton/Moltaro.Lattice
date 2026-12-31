using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes;

// A search by a set of 1, 10 and 100 values beside a search for each value, over IndexedItems of distinct Int64 keys and
// of distinct texts of 8 bytes, alone and through the class. Both take the same values, drawn in no order, each of which
// matches one item, and check what they found; the sets of 100 come once more with their values in the order of the index.
// The windows are those of index-search, and count the items found. A run takes about a minute.
internal static class IndexSearchSetsScenario
{
    public const string Name = "index-search-sets";

    // Divided by every size of a set, as the first place of every reader is, so that a set lies in one round of Shuffled.
    private const int Count = 100_000;

    private const ulong KeySeed = 14;

    private const int TextBytes = 8;

    // The set that is searched with options as well.
    private const int SizeWithOptions = 10;

    // The set whose values are given in the order of the index as well.
    private const int SizeInOrder = 100;

    private static readonly int[] Sizes = [1, 10, 100];

    public static IReadOnlyList<string> Run()
    {
        var places = Shuffled();

        List<string> lines =
        [
            $"Items: {ReadSeries.Number(Count)} of IndexedItems searched through the class for their keys in an order drawn with seed {KeySeed}; a read is one item found, by a search of its own or by a set, so that a set of n compares with n searches by the one line of the single searches",
            IndexSearchScenario.Described,
            "",
        ];

        using (var items = IndexedItems.Ascending(1, Count))
        {
            lines.Add($"Int64, distinct keys: {items.Loaded}");
            lines.AddRange(Lines("Int64, distinct keys", items.ByClass.Index(IndexedItems.KeyIndex(1)), [.. places.Select(place => place + 1L)], Comparer<long>.Default));
            lines.Add("");
        }

        var titles = Enumerable.Range(0, Count).Select(place => TextItems.Distinct(place, TextBytes)).ToArray();

        using (var items = IndexedItems.Load(0, [.. titles.Select((title, place) => IndexedItems.Item.Keyed(place + 1, 0, title))], titled: true))
        {
            var title = $"text of {TextBytes} bytes, Plain, Ordinal, distinct keys";

            lines.Add($"{title}: {items.Loaded}");
            lines.AddRange(Lines(title, items.ByClass.Index(IndexedItems.TitleIndex), [.. places.Select(place => titles[place])], StringComparer.Ordinal));
        }

        return lines;
    }

    // The series of one type of values: a search for each, then the sets, on each count of readers.
    private static IEnumerable<string> Lines<TKey>(string title, ILatticeIndex<IndexedItems.Item> index, TKey[] values, IComparer<TKey> order)
    {
        var inTurn = Enumerable.Range(0, values.Length).ToArray();
        var inOrder = SetsInOrder(values, order);

        foreach (var readers in IndexSearchScenario.Readers)
        {
            var suffix = $"through the class, {IndexSearchScenario.Threads(readers)}, alone";

            yield return $"{title}, a search for each value, {suffix}: {IndexSearchScenario.Series(readers, start => IndexSearchScenario.Searcher(index, values, inTurn, start, firstOnly: false), writer: null)}";

            foreach (var size in Sizes)
            {
                yield return $"{title}, a set of {size}, {suffix}: {IndexSearchScenario.Series(readers, start => new SetSearch<TKey>(index, values, start, size, options: null), writer: null)}";
            }

            yield return $"{title}, a set of {SizeInOrder} given in order, {suffix}: {IndexSearchScenario.Series(readers, start => new SetSearch<TKey>(index, inOrder, start, SizeInOrder, options: null), writer: null)}";

            yield return $"{title}, a set of {SizeWithOptions} with options, {suffix}: {IndexSearchScenario.Series(readers, start => new SetSearch<TKey>(index, values, start, SizeWithOptions, new LatticeFindOptions()), writer: null)}";
        }
    }

    // The same sets of SizeInOrder values, each in the order of the index.
    private static TKey[] SetsInOrder<TKey>(TKey[] values, IComparer<TKey> order)
    {
        TKey[] sets = [.. values];

        for (var start = 0; start < sets.Length; start += SizeInOrder)
        {
            Array.Sort(sets, start, SizeInOrder, order);
        }

        return sets;
    }

    // The places of all items in an order drawn anew for each round, one round after the other: as many as the readers of
    // a series share (IndexSearchScenario.Series), with no place twice in a round.
    private static int[] Shuffled()
    {
        var random = new FixtureRandom(KeySeed);
        var places = new int[ReadSeries.Reads];

        for (var start = 0; start < places.Length; start += Count)
        {
            var round = places.AsSpan(start, Count);

            for (var place = 0; place < round.Length; place++)
            {
                var other = random.Below(place + 1);

                round[place] = round[other];
                round[other] = place;
            }
        }

        return places;
    }

    // A reader that searches the next values of the size of a set together, from its start on, one set a step, and counts
    // the items found.
    private struct SetSearch<TKey>(ILatticeIndex<IndexedItems.Item> index, TKey[] values, int start, int size, LatticeFindOptions? options) : IWindowStep
    {
        private int _next = start;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(bool counting, long counted)
        {
            var key = IndexKey.In(new ReadOnlySpan<TKey>(values, _next, size));

            _next = _next + size == values.Length ? 0 : _next + size;

            var found = 0;

            if (options is not null)
            {
                found = index.Find(key, options).Items.Count;
            }
            else
            {
                foreach (var _ in index.Find(key))
                {
                    found++;
                }
            }

            if (found != size)
            {
                NotTheSet(size, found);
            }

            return found;
        }

        private static void NotTheSet(int size, int found) => throw new InvalidOperationException($"The search by a set of {size} values found {found} items.");
    }
}
