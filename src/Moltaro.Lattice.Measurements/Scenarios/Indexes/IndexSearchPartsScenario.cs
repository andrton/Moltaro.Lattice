using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes;

// Searches of indexes of several fields over CompositeItems, alone and through the class: by the first value, by two
// values, by the full key, and by a value and a range on the second field, or the beginning of its text beside the range an
// application builds for one. Each finds the ten items of its key, or one by a value for every field, enumerates its result to
// the end and checks the count. The windows are those of index-search. A run takes a bit more than a minute.
internal static class IndexSearchPartsScenario
{
    public const string Name = "index-search-parts";

    private const ulong KeySeed = 14;

    public static IReadOnlyList<string> Run()
    {
        using var items = CompositeItems.Load();

        var places = IndexSearchScenario.Places(CompositeItems.Half, KeySeed, ReadSeries.Reads);

        // Every ten of the first half has a Group of its own, so that the first value alone finds ten items; the other
        // searches take the second half, where a thousand items share a Group.
        var (ownNumbers, numbers) = (items.Numbers[..CompositeItems.Half], items.Numbers[CompositeItems.Half..]);
        var (ownTexts, texts) = (items.Texts[..CompositeItems.Half], items.Texts[CompositeItems.Half..]);

        var threeNumbers = items.NumberSet.Index(CompositeItems.ThreeFields);
        var fiveNumbers = items.NumberSet.Index(CompositeItems.FiveFields);
        var threeTexts = items.TextSet.Index(CompositeItems.ThreeFields);

        return
        [
            $"Items: {ReadSeries.Number(CompositeItems.Count)} of each class of CompositeItems, searched through the class at {ReadSeries.Number(places.Length)} places drawn from {ReadSeries.Number(CompositeItems.Half)} with seed {KeySeed}; a read is one search, which finds {CompositeItems.Ten} items, or one by a value for every field",
            IndexSearchScenario.Described,
            items.Loaded,
            "",
            .. Lines("three fixed fields, the first value", threeNumbers, ownNumbers, places, item => IndexKey.Equal(item.Group), CompositeItems.Ten),
            .. Lines("three fixed fields, two values", threeNumbers, numbers, places, item => IndexKey.Equal(item.Group, item.Part), CompositeItems.Ten),
            .. Lines("three fixed fields, the full key", threeNumbers, numbers, places, item => IndexKey.Equal(item.Group, item.Part, item.Number), 1),
            .. Lines("three fixed fields, the first value and a range on the second", threeNumbers, numbers, places, item => IndexKey.Equal(item.Group).Range(IndexBound.Inclusive(item.Part), IndexBound.Inclusive(item.Part)), CompositeItems.Ten),
            "",
            .. Lines("three texts of 8 bytes, the first value", threeTexts, ownTexts, places, item => IndexKey.Equal(item.Group), CompositeItems.Ten),
            .. Lines("three texts of 8 bytes, two values", threeTexts, texts, places, item => IndexKey.Equal(item.Group, item.Part), CompositeItems.Ten),
            .. Lines("three texts of 8 bytes, the full key", threeTexts, texts, places, item => IndexKey.Equal(item.Group, item.Part, item.Number), 1),
            .. Lines("three texts of 8 bytes, the first value and a range on the second", threeTexts, texts, places, item => IndexKey.Equal(item.Group).Range(IndexBound.Inclusive(item.Part), IndexBound.Inclusive(item.Part)), CompositeItems.Ten),
            .. Lines("three texts of 8 bytes, the first value and the first 7 bytes of the second", threeTexts, texts, places, item => IndexKey.Equal(item.Group).ThenStartsWith(item.Part[..7]), CompositeItems.Ten),
            .. Lines("three texts of 8 bytes, the first value and a range from the first 7 bytes of the second to those after them", threeTexts, texts, places, item => IndexKey.Equal(item.Group).Range(IndexBound.Inclusive(item.Part[..7]), IndexBound.Exclusive(After(item.Part[..7]))), CompositeItems.Ten),
            "",

            // Equal takes four values; the range of one value gives the fifth in a build without ThenEqual too.
            .. Lines("five fixed fields, four values and a range of one value on the fifth", fiveNumbers, numbers, places, item => IndexKey.Equal(item.Group, item.Branch, item.Section, item.Part).Range(IndexBound.Inclusive(item.Number), IndexBound.Inclusive(item.Number)), 1),
        ];
    }

    // The first text after every one that begins with the text given, whose last character is a digit.
    private static string After(string beginning) => beginning[..^1] + (char)(beginning[^1] + 1);

    // The series of one form of a search, on each count of readers.
    private static IEnumerable<string> Lines<TEntity>(string title, ILatticeIndex<TEntity> index, TEntity[] items, int[] places, Func<TEntity, IndexKey> keyOf, int found)
        where TEntity : class
    {
        foreach (var readers in IndexSearchScenario.Readers)
        {
            yield return $"{title}, through the class, {IndexSearchScenario.Threads(readers)}, alone: {IndexSearchScenario.Series(readers, start => new KeySearch<TEntity>(index, items, places, keyOf, start, found), writer: null)}";
        }
    }

    // A reader that makes the key of the item at each place in turn, from its start on, and searches it, one search a step.
    private struct KeySearch<TEntity>(ILatticeIndex<TEntity> index, TEntity[] items, int[] places, Func<TEntity, IndexKey> keyOf, int start, int expected) : IWindowStep
        where TEntity : class
    {
        private int _next = start;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(bool counting, long counted)
        {
            var place = places[_next];

            _next = _next + 1 == places.Length ? 0 : _next + 1;

            var found = 0;

            foreach (var _ in index.Find(keyOf(items[place])))
            {
                found++;
            }

            if (found != expected)
            {
                NotTheItems(place, found, expected);
            }

            return 1;
        }

        private static void NotTheItems(int place, int found, int expected) => throw new InvalidOperationException($"The search for the key at place {place} found {found} items, not {expected}.");
    }
}
