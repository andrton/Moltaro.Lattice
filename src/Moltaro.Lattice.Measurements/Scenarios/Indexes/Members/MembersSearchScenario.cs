using System.Globalization;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;

// Searches through the three indexes over members of a ProductCatalog, by the class:
// - by a barcode, which finds one product;
// - by one word, one of 100 that are in few products and one of 10 that are in many;
// - by two words of one product, as somebody types them: the one in fewer products is searched, the other is a condition;
// - by the type and three characteristics of one product: the first is searched, the other two are conditions;
// - a page of 50 products in the order of their words: from a word on, and from a word down.
// A read is one search, enumerated to its end. A line gives how many products its key has on average and how many of them
// the search returns. The conditions are made before the windows, which are those of index-search. Every search by a key
// checks the number of the products and the sum of their Ids, a page its size and its first product.
//
// The windows of a start take 35 seconds, after one load of the products.
internal static class MembersSearchScenario
{
    public const string Name = "index-members-search";

    private const int Searches = 10_000;

    private const int PageSize = 50;

    // The places in the vocabulary of the words of few products and of many.
    private const int Rare = 6_000;

    private const int Common = 40;

    private const ulong Seed = 46;

    public static IReadOnlyList<string> Run(int products)
    {
        var catalog = new ProductCatalog(products);

        using var items = catalog.Load(indexed: true);

        var random = new FixtureRandom(Seed);
        var places = IndexSearchScenario.Places(Searches, Seed, ReadSeries.Reads);
        var having = ByWord(catalog);

        List<string> lines =
        [
            $"Products: {ReadSeries.Number(products)} of ProductCatalog; {ReadSeries.Number(Searches)} searches of each kind drawn with seed {Seed}",
            IndexSearchScenario.Described,
            items.Loaded,
            "",
        ];

        (string Title, string Index, Search[] Searches)[] kinds =
        [
            ("by a barcode", ProductCatalog.ByBarcode, Drawn(() => Barcode(catalog, random))),
            ("by one word of few products", ProductCatalog.ByWord, Drawn(() => Word(having, ProductCatalog.Vocabulary[Rare + random.Below(100)]))),
            ("by one word of many products", ProductCatalog.ByWord, Drawn(() => Word(having, ProductCatalog.Vocabulary[Common + random.Below(10)]))),
            ("by two words, one searched and one a condition", ProductCatalog.ByWord, Drawn(() => TwoWords(items, catalog, having, random))),
            ("by type and three characteristics, one searched and two conditions", ProductCatalog.ByTypeAndCharacteristic, Characteristics(items, catalog, random)),
        ];

        foreach (var (title, name, searches) in kinds)
        {
            var index = items.ByClass.Index(name);
            var matches = $"{Average(searches, search => search.Matches)} products of the key and {Average(searches, search => search.Found)} returned on average";

            foreach (var readers in IndexSearchScenario.Readers)
            {
                lines.Add($"{title}, {matches}, {IndexSearchScenario.Threads(readers)}: {IndexSearchScenario.Series(readers, start => new Reader(index, searches, places, start), writer: null)}");
            }
        }

        // The words in the middle half of their order, so that a page is full in either direction.
        string[] words = [.. having.Keys.Order(StringComparer.OrdinalIgnoreCase)];
        string[] starts = [.. Enumerable.Range(0, Searches).Select(_ => words[(words.Length / 4) + random.Below(words.Length / 2)])];

        foreach (var reverse in new[] { false, true })
        {
            foreach (var readers in IndexSearchScenario.Readers)
            {
                lines.Add($"a page of {PageSize} {(reverse ? "from a word down" : "from a word on")}, {IndexSearchScenario.Threads(readers)}: {IndexSearchScenario.Series(readers, start => new PageReader(items.ByClass.Index(ProductCatalog.ByWord), starts, reverse, places, start), writer: null)}");
            }
        }

        return lines;
    }

    private static Search[] Drawn(Func<Search> draw) => [.. Enumerable.Range(0, Searches).Select(_ => draw())];

    private static Dictionary<string, List<CatalogProduct>> ByWord(ProductCatalog catalog)
    {
        var having = new Dictionary<string, List<CatalogProduct>>();

        foreach (var product in catalog.Products)
        {
            foreach (var word in product.Words)
            {
                if (!having.TryGetValue(word, out var products))
                {
                    products = [];
                    having.Add(word, products);
                }

                products.Add(product);
            }
        }

        return having;
    }

    private static Search Barcode(ProductCatalog catalog, FixtureRandom random)
    {
        var product = catalog.Products[random.Below(catalog.Products.Length)];

        return Of(IndexKey.Equal(product.Barcodes.First()), [], matches: 1, [product]);
    }

    private static Search Word(Dictionary<string, List<CatalogProduct>> having, string word)
    {
        var products = having.GetValueOrDefault(word, []);

        return Of(IndexKey.Equal(word), [], products.Count, products);
    }

    private static Search TwoWords(LoadedItems<CatalogProduct> items, ProductCatalog catalog, Dictionary<string, List<CatalogProduct>> having, FixtureRandom random)
    {
        string[] words = [.. catalog.Products[random.Below(catalog.Products.Length)].Words];
        var first = random.Below(words.Length);
        var second = (first + 1 + random.Below(words.Length - 1)) % words.Length;
        var (rarer, other) = having[words[first]].Count <= having[words[second]].Count ? (words[first], words[second]) : (words[second], words[first]);

        return Of(
            IndexKey.Equal(rarer),
            [items.ByClass.Index(ProductCatalog.ByWord).Condition(IndexKey.Equal(other))],
            having[rarer].Count,
            having[rarer].Where(product => product.Words.Contains(other)));
    }

    private static Search[] Characteristics(LoadedItems<CatalogProduct> items, ProductCatalog catalog, FixtureRandom random)
    {
        var index = items.ByClass.Index(ProductCatalog.ByTypeAndCharacteristic);
        var ofType = catalog.Products.ToLookup(product => product.Type);

        return Drawn(() =>
        {
            var product = catalog.Products[random.Below(catalog.Products.Length)];
            var wanted = product.Characteristics.Take(3).ToList();
            var keys = wanted.Select(one => IndexKey.Equal(product.Type, one.Feature, one.Number)).ToList();
            var first = ofType[product.Type].Where(other => Has(other, wanted[0])).ToList();

            return Of(keys[0], [index.Condition(keys[1]), index.Condition(keys[2])], first.Count, first.Where(other => Has(other, wanted[1]) && Has(other, wanted[2])));
        });
    }

    private static bool Has(CatalogProduct product, CatalogCharacteristic wanted) =>
        product.Characteristics.Exists(one => one.Feature == wanted.Feature && one.Number == wanted.Number);

    private static Search Of(IndexKey key, LatticeIndexCondition<CatalogProduct>[] conditions, int matches, IEnumerable<CatalogProduct> found)
    {
        var ids = found.Select(product => product.Id).ToList();

        return new Search(key, conditions, matches, ids.Count, ids.Sum());
    }

    private static string Average(Search[] searches, Func<Search, int> count) => searches.Average(count).ToString("F1", CultureInfo.InvariantCulture);

    // A search, the products that have its key, and what it has to return: how many of them, and the sum of their Ids.
    private sealed record Search(IndexKey Key, LatticeIndexCondition<CatalogProduct>[] Conditions, int Matches, int Found, long Ids);

    // A reader that makes the search of each place in turn, from its start on.
    private struct Reader(ILatticeIndex<CatalogProduct> index, Search[] searches, int[] places, int start) : IWindowStep
    {
        private int _next = start;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(bool counting, long counted)
        {
            var search = searches[places[_next]];

            _next = _next + 1 == places.Length ? 0 : _next + 1;

            var products = search.Conditions.Length == 0 ? index.Find(search.Key) : index.Find(search.Key, search.Conditions);
            var found = 0;
            var ids = 0L;

            foreach (var product in products)
            {
                found++;
                ids += product.Id;
            }

            if (found != search.Found || ids != search.Ids)
            {
                NotTheProducts(search, found, ids);
            }

            return 1;
        }

        private static void NotTheProducts(Search search, int found, long ids) =>
            throw new InvalidOperationException($"The search for {search.Key} found {found} products whose Ids add up to {ids}, not {search.Found} and {search.Ids}.");
    }

    // A reader that takes the page from the word of each place in turn, from its start on.
    private struct PageReader(ILatticeIndex<CatalogProduct> index, string[] words, bool reverse, int[] places, int start) : IWindowStep
    {
        private readonly LatticeFindOptions _options = new() { Reverse = reverse, Limit = PageSize };

        private int _next = start;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(bool counting, long counted)
        {
            var word = words[places[_next]];

            _next = _next + 1 == places.Length ? 0 : _next + 1;

            var bound = IndexBound.Inclusive(word);
            var page = index.Find(reverse ? IndexKey.All.Range(null, bound) : IndexKey.All.Range(bound, null), _options);

            if (page.Items.Count != PageSize || !page.HasMore || !page.Items[0].Words.Contains(word))
            {
                NotThePage(word, page.Items.Count);
            }

            return 1;
        }

        private static void NotThePage(string word, int found) =>
            throw new InvalidOperationException($"The page from {word} has {found} products, or its first one does not have the word, or nothing follows it.");
    }
}
