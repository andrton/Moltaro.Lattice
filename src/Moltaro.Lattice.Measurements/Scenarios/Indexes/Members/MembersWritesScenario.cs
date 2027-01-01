using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;

// What the three indexes over members of a ProductCatalog cost a write, against the same products without them: replaces
// through the class that change only the price, which no index has; one word of twenty; and every word. A product goes to its
// changed state (ProductCatalog.Changed) and back with its next replace. The callers and the windows are those of
// index-writes, 1 and 8, each on products of its own. Every series starts from the products as they were loaded, and ends
// with a check of the entries and of what the changed words find.
//
// The windows of a start take 30 seconds, beside two loads of the products.
internal static class MembersWritesScenario
{
    public const string Name = "index-members-writes";

    // The products of a series whose words are searched after it.
    private const int Checked = 10;

    private static readonly int[] Callers = [1, 8];

    private static readonly (string Title, int Words)[] Kinds =
    [
        ("changing only the price", 0),
        ("changing one word of twenty", 1),
        ("changing every word", ProductCatalog.WordsOfOne),
    ];

    public static IReadOnlyList<string> Run(int products)
    {
        var catalog = new ProductCatalog(products);

        List<string> lines =
        [
            $"Products: {ReadSeries.Number(products)} of ProductCatalog",
            "Callers: each awaits every write before the next, on products of its own",
            IndexSearchScenario.Described,
        ];

        foreach (var indexed in new[] { true, false })
        {
            using var items = catalog.Load(indexed);

            lines.Add("");
            lines.Add(items.Loaded);

            foreach (var (title, words) in Kinds)
            {
                var changed = Array.ConvertAll(catalog.Products, product => ProductCatalog.Changed(product, words, characteristics: 0));

                foreach (var callers in Callers)
                {
                    var isChanged = new bool[products];

                    lines.Add($"{MembersFigures.Form(indexed)}, {IndexWritesScenario.CallersOf(callers)}, replaces {title}: {IndexWritesScenario.Series(callers, (caller, _) => Replacer(items, catalog.Products, changed, isChanged, caller, callers))}");

                    Check(items, catalog, changed, isChanged, indexed);
                    Restore(items, catalog.Products, isChanged);
                }
            }
        }

        return lines;
    }

    // Caller c of n replaces the products at the places c, c + n, c + 2n and so on, and from c again after the last.
    private static Func<int> Replacer(LoadedItems<CatalogProduct> items, CatalogProduct[] products, CatalogProduct[] changed, bool[] isChanged, int caller, int callers)
    {
        var place = caller;

        return () =>
        {
            isChanged[place] = !isChanged[place];
            IndexedItems.Wait(items.ByClass.ReplaceAsync(isChanged[place] ? changed[place] : products[place]));
            place += callers;

            if (place >= products.Length)
            {
                place = caller;
            }

            return 1;
        };
    }

    private static void Check(LoadedItems<CatalogProduct> items, ProductCatalog catalog, CatalogProduct[] changed, bool[] isChanged, bool indexed)
    {
        catalog.CheckEntries(items.Database, indexed);

        for (var place = 0; place < Checked; place++)
        {
            var (now, other) = isChanged[place] ? (changed[place], catalog.Products[place]) : (catalog.Products[place], changed[place]);

            ProductCatalog.CheckState(items, now, other, indexed);
        }
    }

    private static void Restore(LoadedItems<CatalogProduct> items, CatalogProduct[] products, bool[] isChanged)
    {
        for (var place = 0; place < products.Length; place++)
        {
            if (isChanged[place])
            {
                IndexedItems.Wait(items.ByClass.ReplaceAsync(products[place]));
            }
        }
    }
}
