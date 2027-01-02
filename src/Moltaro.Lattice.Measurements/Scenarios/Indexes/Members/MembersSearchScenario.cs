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
// - a page of 50 products in the order of their words: from a word on, and from a word down;
// - what somebody has typed so far, three letters of a word or of two words of one product: a page of 20 products;
// - a count, by a word of about 2,500 products and by three letters of a word.
// A read is one search, enumerated to its end, or one count. A line gives how many products its key has on average and how
// many of them the search returns. The conditions are made before the windows, which are those of index-search. Every search
// by a key checks the number of the products and the sum of their Ids, a page its size, and its first product when it begins
// at a word, and a count its number.
//
// The windows of a start take 55 seconds, after one load of the products.
internal static class MembersSearchScenario
{
    public const string Name = "index-members-search";

    private const int Searches = 10_000;

    private const int PageSize = 50;

    // The products on a page of what was typed, and the letters typed of a word.
    private const int TypedPageSize = 20;

    private const int TypedLetters = 3;

    // The products of a word that is counted, of which the ones nearest to it are taken.
    private const int Counted = 2_500;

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
        var having = ByText(catalog, product => product.Words);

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
            ("by two words, one searched and one a condition", ProductCatalog.ByWord, Drawn(() => TwoWords(items, catalog, having, random, product => product.Words, word => IndexKey.Equal(word)))),
            ("by type and three characteristics, one searched and two conditions", ProductCatalog.ByTypeAndCharacteristic, Characteristics(items, catalog, random)),
        ];

        foreach (var (title, name, searches) in kinds)
        {
            var index = items.ByClass.Index(name);
            var matches = Matches(searches);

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

        var typed = ByText(catalog, Typed);
        string[] counted = [.. having.OrderBy(word => Math.Abs(word.Value.Count - Counted)).ThenBy(word => word.Key, StringComparer.Ordinal).Take(10).Select(word => word.Key)];
        var byLetters = Drawn(() => Beginning(catalog, typed, random));

        (string Title, Search[] Searches, bool Counts)[] asTyped =
        [
            ($"a page of {TypedPageSize} by three letters of a word", byLetters, false),
            ($"a page of {TypedPageSize} by three letters of each of two words, one searched and one a condition", Drawn(() => TwoWords(items, catalog, typed, random, Typed, IndexKey.StartsWith)), false),
            ("a count by one word", Drawn(() => Word(having, counted[random.Below(counted.Length)])), true),
            ("a count by three letters of a word", byLetters, true),
        ];

        foreach (var (title, searches, counts) in asTyped)
        {
            foreach (var readers in IndexSearchScenario.Readers)
            {
                lines.Add($"{title}, {Matches(searches)}, {IndexSearchScenario.Threads(readers)}: {IndexSearchScenario.Series(readers, start => new TypedReader(items.ByClass.Index(ProductCatalog.ByWord), searches, counts, places, start), writer: null)}");
            }
        }

        return lines;
    }

    private static string Matches(Search[] searches) =>
        $"{Average(searches, search => search.Matches)} products of the key and {Average(searches, search => search.Found)} found on average";

    // What somebody typed for each word of a product, each once.
    private static IEnumerable<string> Typed(CatalogProduct product) => product.Words.Select(word => word[..TypedLetters]).Distinct();

    private static Search[] Drawn(Func<Search> draw) => [.. Enumerable.Range(0, Searches).Select(_ => draw())];

    // The products that have each text, of the different texts the function gives for a product.
    private static Dictionary<string, List<CatalogProduct>> ByText(ProductCatalog catalog, Func<CatalogProduct, IEnumerable<string>> textsOf)
    {
        var having = new Dictionary<string, List<CatalogProduct>>();

        foreach (var product in catalog.Products)
        {
            foreach (var text in textsOf(product))
            {
                if (!having.TryGetValue(text, out var products))
                {
                    products = [];
                    having.Add(text, products);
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

    private static Search Beginning(ProductCatalog catalog, Dictionary<string, List<CatalogProduct>> typed, FixtureRandom random)
    {
        string[] letters = [.. Typed(catalog.Products[random.Below(catalog.Products.Length)])];
        var beginning = letters[random.Below(letters.Length)];
        var products = typed[beginning];

        return Of(IndexKey.StartsWith(beginning), [], products.Count, products);
    }

    // Two of the texts of one product, its words or what was typed of them: the one fewer products have is searched.
    private static Search TwoWords(
        LoadedItems<CatalogProduct> items,
        ProductCatalog catalog,
        Dictionary<string, List<CatalogProduct>> having,
        FixtureRandom random,
        Func<CatalogProduct, IEnumerable<string>> textsOf,
        Func<string, IndexKey> keyOf)
    {
        string[] words = [.. textsOf(catalog.Products[random.Below(catalog.Products.Length)])];
        var first = random.Below(words.Length);
        var second = (first + 1 + random.Below(words.Length - 1)) % words.Length;
        var (rarer, other) = having[words[first]].Count <= having[words[second]].Count ? (words[first], words[second]) : (words[second], words[first]);

        return Of(
            keyOf(rarer),
            [items.ByClass.Index(ProductCatalog.ByWord).Condition(keyOf(other))],
            having[rarer].Count,
            having[rarer].Where(product => textsOf(product).Contains(other)));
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

    // A reader that takes the first page of the search of each place in turn, or only the number of its products, from its
    // start on.
    private struct TypedReader(ILatticeIndex<CatalogProduct> index, Search[] searches, bool counts, int[] places, int start) : IWindowStep
    {
        private readonly LatticeFindOptions _options = new() { Limit = TypedPageSize };

        private int _next = start;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(bool counting, long counted)
        {
            var search = searches[places[_next]];

            _next = _next + 1 == places.Length ? 0 : _next + 1;

            var expected = counts ? search.Found : Math.Min(search.Found, TypedPageSize);
            var found = counts ? index.Count(search.Key, search.Conditions) : index.Find(search.Key, _options, search.Conditions).Items.Count;

            if (found != expected)
            {
                NotAsMany(search, found, expected);
            }

            return 1;
        }

        private static void NotAsMany(Search search, int found, int expected) =>
            throw new InvalidOperationException($"The search for {search.Key} gave {found} products, not {expected}.");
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
