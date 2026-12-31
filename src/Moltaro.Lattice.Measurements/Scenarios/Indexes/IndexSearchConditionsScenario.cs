using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes;

// A search with a condition on a second index over SelectiveItem, by one reader through the class: beside Find by the same
// key and a filter in the application, where the condition keeps one in 2, 10 and 100 of 1,000 matches; and where it keeps
// ten of 10,000, by one value and by a set, beside one index over both fields. Every search checks the entities it was
// given. The windows are those of index-search, and count the entities kept. A run takes about half a minute.
internal static class IndexSearchConditionsScenario
{
    public const string Name = "index-search-conditions";

    private const ulong KeySeed = 14;

    // The value every condition of one value asks for.
    private const long Wanted = 1;

    private const int OfSmall = SelectiveItem.Count / SelectiveItem.Smalls;

    private const int OfLarge = SelectiveItem.Count / SelectiveItem.Larges;

    // The matches of a value of Large that its conditions keep.
    private const int Few = 10;

    private const int SetSize = 100;

    public static IReadOnlyList<string> Run()
    {
        using var items = new LoadedItems<SelectiveItem>(SelectiveItem.Schema(), [.. Enumerable.Range(0, SelectiveItem.Count).Select(SelectiveItem.At)]);

        ILatticeIndex<SelectiveItem> Index(string name) => items.ByClass.Index(name);

        // Ten of them have each value of Large: 1,001 times a number ends in the last digit of the number.
        long[] singles = [.. Enumerable.Range(0, SetSize).Select(number => 1_001L * number)];

        return
        [
            $"Items: {ReadSeries.Number(SelectiveItem.Count)} of SelectiveItem, searched for keys drawn with seed {KeySeed}; every search is enumerated to its end; the conditions are made once, before the windows",
            IndexSearchScenario.Described,
            items.Loaded,
            "",
            .. AgainstAFilter(items, 2, nameof(SelectiveItem.Half), item => item.Half == Wanted),
            .. AgainstAFilter(items, 10, nameof(SelectiveItem.Tenth), item => item.Tenth == Wanted),
            .. AgainstAFilter(items, 100, nameof(SelectiveItem.Hundredth), item => item.Hundredth == Wanted),
            "",
            Line(new Case(
                $"{Few} of {ReadSeries.Number(OfLarge)} matches kept, Find with a condition of one value on a second index",
                Index(nameof(SelectiveItem.Large)),
                Keys(SelectiveItem.Larges, value => IndexKey.Equal(value)),
                Index(nameof(SelectiveItem.Thousandth)).Condition(IndexKey.Equal(Wanted)),
                item => item.Thousandth == Wanted,
                Returned: Few,
                Kept: Few)),
            Line(new Case(
                $"{Few} of {ReadSeries.Number(OfLarge)} matches kept, Find with a condition of a set of {SetSize} values on a second index",
                Index(nameof(SelectiveItem.Large)),
                Keys(SelectiveItem.Larges, value => IndexKey.Equal(value)),
                Index(nameof(SelectiveItem.Single)).Condition(IndexKey.In<long>(singles)),
                item => singles.Contains(item.Single),
                Returned: Few,
                Kept: Few)),
            Line(new Case(
                $"the {Few} entities of the condition of one value, Find without a condition by one index over both fields",
                Index(SelectiveItem.Composite),
                Keys(SelectiveItem.Larges, value => IndexKey.Equal(value, Wanted)),
                Condition: null,
                item => item.Thousandth == Wanted,
                Returned: Few,
                Kept: Few)),
        ];
    }

    // The two ways to the matches of a value of Small that have the wanted value in the field given, one in so many.
    private static IEnumerable<string> AgainstAFilter(LoadedItems<SelectiveItem> items, int oneIn, string field, Func<SelectiveItem, bool> keeps)
    {
        var kept = OfSmall / oneIn;
        var title = $"1 in {oneIn} of {ReadSeries.Number(OfSmall)} matches kept";
        var index = items.ByClass.Index(nameof(SelectiveItem.Small));
        var keys = Keys(SelectiveItem.Smalls, value => IndexKey.Equal(value));
        var condition = items.ByClass.Index(field).Condition(IndexKey.Equal(Wanted));

        yield return Line(new Case($"{title}, Find with a condition on a second index", index, keys, condition, keeps, Returned: kept, Kept: kept));
        yield return Line(new Case($"{title}, Find and a filter in the application", index, keys, Condition: null, keeps, Returned: OfSmall, Kept: kept));
    }

    private static IndexKey[] Keys(int values, Func<long, IndexKey> keyOf) => [.. Enumerable.Range(0, values).Select(value => keyOf(value))];

    private static string Line(Case search)
    {
        var places = IndexSearchScenario.Places(search.Keys.Length, KeySeed, ReadSeries.Reads);

        return $"{search.Title}, a read is one entity kept, through the class, {IndexSearchScenario.Threads(1)}, alone: {IndexSearchScenario.Series(1, start => new Reader(search, places, start), writer: null)}";
    }

    // One form of a search: how many entities Find returns for each of its keys, and how many of them the filter keeps.
    private sealed record Case(
        string Title,
        ILatticeIndex<SelectiveItem> Index,
        IndexKey[] Keys,
        LatticeIndexCondition<SelectiveItem>? Condition,
        Func<SelectiveItem, bool> Keeps,
        int Returned,
        int Kept);

    // A reader that searches the key of each place in turn, from its start on, one search a step, and counts the entities
    // kept. What a condition let through goes through the filter too, as a check.
    private struct Reader(Case search, int[] places, int start) : IWindowStep
    {
        private int _next = start;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(bool counting, long counted)
        {
            var key = search.Keys[places[_next]];

            _next = _next + 1 == places.Length ? 0 : _next + 1;

            var matches = search.Condition is { } condition ? search.Index.Find(key, condition) : search.Index.Find(key);
            var returned = 0;
            var kept = 0;

            foreach (var item in matches)
            {
                returned++;

                if (search.Keeps(item))
                {
                    kept++;
                }
            }

            if (returned != search.Returned || kept != search.Kept)
            {
                NotTheEntities(search, returned, kept);
            }

            return kept;
        }

        private static void NotTheEntities(Case search, int returned, int kept) =>
            throw new InvalidOperationException($"{search.Title}: a search returned {returned} entities and {kept} were kept, not {search.Returned} and {search.Kept}.");
    }
}
