using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// The catalog of the scenarios of an index over members, the same on every run: products of 40 types, each with 20 words,
// 3 barcodes of its own and 15 characteristics of different features. A few words and features, the first of their lists,
// are in very many products and most are in few (Skewed): of 20,000 words the first is in about every second product and
// the one in the middle in one of 2,000; of 200 features the first is in nearly every product, the one in the middle in one of 12.
internal sealed class ProductCatalog
{
    // The products of a run that names no other number.
    public const int Count = 50_000;

    public const int WordsOfOne = 20;

    public const int CharacteristicsOfOne = 15;

    // The entries one product has in the three indexes.
    public const int EntriesOfOne = WordsOfOne + BarcodesOfOne + CharacteristicsOfOne;

    public const string ByWord = "ByWord";

    public const string ByBarcode = "ByBarcode";

    public const string ByTypeAndCharacteristic = "ByTypeAndCharacteristic";

    private const int BarcodesOfOne = 3;

    private const int Types = 40;

    private const int Features = 200;

    // The different numbers a feature has.
    private const int Numbers = 20;

    private const ulong WordSeed = 43;

    private const ulong ProductSeed = 44;

    private const ulong ChangeSeed = 45;

    public ProductCatalog(int count) => Products = ProductsFrom(0, count);

    // 20,000 different words of 4 to 11 letters, a to z.
    public static IReadOnlyList<string> Vocabulary { get; } = Words(20_000);

    // The product at a place has the place plus one as its Id.
    public CatalogProduct[] Products { get; }

    // The products at so many places from the one given on, which may lie beyond those of a catalog.
    public static CatalogProduct[] ProductsFrom(int place, int count) => [.. Enumerable.Range(place, count).Select(At)];

    public static LatticeSchema Schema(bool indexed)
    {
        var indexes = indexed
            ? $$"""
                { "Id": 1, "Name": "{{ByWord}}", "Fields": [[5, "Element"]] },
                { "Id": 2, "Name": "{{ByBarcode}}", "Fields": [[6, "Element"]] },
                { "Id": 3, "Name": "{{ByTypeAndCharacteristic}}", "Fields": [3, [7, "Element", 1], [7, "Element", 2]] }
                """
            : "";

        return LatticeSchema.Compile($$"""
            {
              "OwnedTypes": [
                {
                  "Id": 1, "Name": "Characteristic", "ClrType": "{{typeof(CatalogCharacteristic).FullName}}",
                  "Fields": [
                    { "Id": 1, "Name": "Feature", "Type": "Int32" },
                    { "Id": 2, "Name": "Number", "Type": "Decimal" },
                    { "Id": 3, "Name": "Text", "Type": "String" }
                  ]
                }
              ],
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Product", "ClrType": "{{typeof(CatalogProduct).FullName}}",
                  "Fields": [
                    { "Id": 1, "Name": "Id", "Type": "Int64" },
                    { "Id": 2, "Name": "Name", "Type": "String" },
                    { "Id": 3, "Name": "Type", "Type": "Int32" },
                    { "Id": 4, "Name": "Price", "Type": "Decimal" },
                    { "Id": 5, "Name": "Words", "Type": "Set", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } },
                    { "Id": 6, "Name": "Barcodes", "Type": "Set", "Element": { "Type": "String" } },
                    { "Id": 7, "Name": "Characteristics", "Type": "List", "Element": { "Type": "Owned", "OwnedType": "Characteristic" } }
                  ],
                  "PrimaryKey": [1],
                  "Indexes": [ {{indexes}} ]
                }
              ]
            }
            """);
    }

    // A MemoryOnly database of the products, with the three indexes or without them.
    public LoadedItems<CatalogProduct> Load(bool indexed, EngineTestInputs? inputs = null) => new(Schema(indexed), Products, inputs);

    // The product as a write changes it: another price, so many of its words gone and as many it did not have in their
    // place, and another number in so many of its characteristics. Each of these words and numbers is an entry that goes and
    // one that comes.
    public static CatalogProduct Changed(CatalogProduct product, int words, int characteristics)
    {
        var random = new FixtureRandom((ChangeSeed * 1_000_003) + (ulong)product.Id);
        HashSet<string> changed = [.. product.Words.Skip(words)];

        while (changed.Count < product.Words.Count)
        {
            var word = Word(random);

            if (!product.Words.Contains(word))
            {
                changed.Add(word);
            }
        }

        return new CatalogProduct
        {
            Id = product.Id,
            Name = product.Name,
            Type = product.Type,
            Price = product.Price + 1,
            Words = changed,
            Barcodes = product.Barcodes,
            Characteristics =
            [
                .. product.Characteristics.Take(characteristics).Select(old => new CatalogCharacteristic { Feature = old.Feature, Number = (old.Number + 1) % Numbers, Text = old.Text }),
                .. product.Characteristics.Skip(characteristics),
            ],
        };
    }

    // Every state of a product has the same number of entries, so the three indexes have as many at any point of rest.
    public void CheckEntries(EngineDatabase database, bool indexed)
    {
        var expected = indexed ? (long)Products.Length * EntriesOfOne : 0;
        var entries = 0L;

        foreach (var index in database.Parts!.Tables.InSchemaOrder[0].MemberIndexes)
        {
            entries += index.Entries;
        }

        if (entries != expected)
        {
            throw new InvalidOperationException($"The indexes have {entries} entries, not {expected}.");
        }
    }

    // That the product has the price it has now and, by the index, is found by each word it has now and by none that only the
    // other of its two states has.
    public static void CheckState(LoadedItems<CatalogProduct> items, CatalogProduct now, CatalogProduct other, bool indexed)
    {
        if (items.ByClass.Get(now.Id)?.Price != now.Price)
        {
            throw new InvalidOperationException($"The product {now.Id} does not have the price of its last write.");
        }

        if (!indexed)
        {
            return;
        }

        var byWord = items.ByClass.Index(ByWord);

        foreach (var word in now.Words.Union(other.Words))
        {
            if (byWord.Find(IndexKey.Equal(word)).Any(product => product.Id == now.Id) != now.Words.Contains(word))
            {
                throw new InvalidOperationException($"The search for {word} does not find the product {now.Id} as its last write left it.");
            }
        }
    }

    private static CatalogProduct At(int place)
    {
        var random = new FixtureRandom((ProductSeed * 1_000_003) + (ulong)place);
        var words = new HashSet<string>();
        var characteristics = new Dictionary<int, CatalogCharacteristic>();

        while (words.Count < WordsOfOne)
        {
            words.Add(Word(random));
        }

        while (characteristics.Count < CharacteristicsOfOne)
        {
            var feature = Skewed(random, Features);

            characteristics.TryAdd(feature, new CatalogCharacteristic { Feature = feature, Number = random.Below(Numbers), Text = Word(random) });
        }

        return new CatalogProduct
        {
            Id = place + 1L,
            Name = string.Join(' ', words.Take(3)),
            Type = random.Below(Types),
            Price = random.Below(1_000_000) / 100m,
            Words = words,
            Barcodes = [.. Enumerable.Range(0, BarcodesOfOne).Select(barcode => Barcode(((long)place * BarcodesOfOne) + barcode))],
            Characteristics = [.. characteristics.Values],
        };
    }

    private static string Word(FixtureRandom random) => Vocabulary[Skewed(random, Vocabulary.Count)];

    // A place from 0 to bound less one, a low one far more often: an even draw, cubed.
    private static int Skewed(FixtureRandom random, int bound)
    {
        var drawn = (long)random.Below(bound);

        return (int)(drawn * drawn * drawn / ((long)bound * bound));
    }

    // 13 digits, different for each number: the factor has no divisor in common with the 10,000,000,000 it is taken within.
    private static string Barcode(long number) => "590" + (number * 7_368_787 % 10_000_000_000).ToString("D10", CultureInfo.InvariantCulture);

    private static string[] Words(int count)
    {
        var random = new FixtureRandom(WordSeed);
        var words = new HashSet<string>();

        while (words.Count < count)
        {
            var letters = new char[4 + random.Below(8)];

            for (var place = 0; place < letters.Length; place++)
            {
                letters[place] = (char)('a' + random.Below(26));
            }

            words.Add(new string(letters));
        }

        return [.. words];
    }
}
