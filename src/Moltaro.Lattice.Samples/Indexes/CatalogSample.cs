using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Indexes;

// A catalog whose products are found by any member of their collections: by one of several barcodes, by a characteristic
// that only some kinds of products have, by a price in one currency and by the words typed into a search box. An index
// goes into a collection by the word "Element" for a List or a Set, and by "Key" or "Value" for a Map.
internal static class CatalogSample
{
    private const int Material = 1;
    private const int Diameter = 2;
    private const int Length = 3;

    private const string SchemaJson = """
        {
          "OwnedTypes": [
            {
              "Id": 1, "Name": "Characteristic", "ClrType": "Moltaro.Lattice.Samples.Indexes.Characteristic",
              "Fields": [
                { "Id": 1, "Name": "Feature", "Type": "Int32" },
                { "Id": 2, "Name": "Number", "Type": "Decimal", "Nullable": true },
                { "Id": 3, "Name": "Text", "Type": "String", "Nullable": true }
              ]
            }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Product", "ClrType": "Moltaro.Lattice.Samples.Indexes.Product",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Kind", "Type": "String" },
                { "Id": 3, "Name": "Name", "Type": "String" },
                { "Id": 4, "Name": "Barcodes", "Type": "Set", "Element": { "Type": "String" } },
                { "Id": 5, "Name": "Words", "Type": "Set", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } },
                { "Id": 6, "Name": "Characteristics", "Type": "List", "Element": { "Type": "Owned", "OwnedType": "Characteristic" } },
                { "Id": 7, "Name": "Prices", "Type": "Map", "Key": { "Type": "String" }, "Value": { "Type": "Decimal" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByBarcode", "Fields": [[4, "Element"]] },
                { "Id": 2, "Name": "ByWord", "Fields": [[5, "Element"]] },
                { "Id": 3, "Name": "ByKindAndNumber", "Fields": [2, [6, "Element", 1], [6, "Element", 2]] },
                { "Id": 4, "Name": "ByText", "Fields": [[6, "Element", 1], [6, "Element", 3]] },
                { "Id": 5, "Name": "ByPrice", "Fields": [[7, "Key"], [7, "Value"]] }
              ]
            }
          ]
        }
        """;

    public static async Task RunAsync()
    {
        Console.WriteLine("== A catalog ==");

        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "catalog",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = LatticeSchema.Compile(SchemaJson),
        });

        var products = database.Set<Product>();
        await FillAsync(products);

        FindByBarcode(products);
        FindByCharacteristics(products);
        FindByPrice(products);
        await ChangeBarcodeAsync(products);
        FindWhileTyping(products);
        Console.WriteLine();
    }

    // A product is found by each of its barcodes. Nothing in the database stops two products from having the same one, so
    // this is a search that could return several. While a batch moves a barcode from one product to another, a search may
    // find neither of them: search once more before you tell someone that there is no such product.
    private static void FindByBarcode(ILatticeSet<Product> products)
    {
        var byBarcode = products.Index("ByBarcode");

        foreach (var scanned in new[] { "4006381333931", "0000000000000" })
        {
            var product = byBarcode.Find(IndexKey.Equal(scanned)).FirstOrDefault();

            Console.WriteLine($"Barcode {scanned}: {product?.Name ?? "no such product"}");
        }
    }

    // Steel screws of 4 mm. The values of one key belong to one characteristic: a screw with a diameter of 6 and a length of
    // 4 is not found. The material is another characteristic, so it is a condition of its own.
    private static void FindByCharacteristics(ILatticeSet<Product> products)
    {
        var steel = products.Index("ByText").Condition(IndexKey.Equal(Material, "steel"));
        var screws = products.Index("ByKindAndNumber").Find(IndexKey.Equal("screw", Diameter, 4), steel);

        Console.WriteLine($"Steel screws of 4 mm: {Describe(screws)}");
    }

    // The key of a Map and its value can stand in one key of an index: the currency first, and a range of its price. The
    // products come from the cheapest on.
    private static void FindByPrice(ILatticeSet<Product> products)
    {
        var tenToTwenty = IndexKey.Equal("EUR").Range(IndexBound.Inclusive(10), IndexBound.Inclusive(20));

        Console.WriteLine($"10 to 20 euro: {Describe(products.Index("ByPrice").Find(tenToTwenty))}");
    }

    // An update of the collection changes by what the product is found, as a replace does.
    private static async Task ChangeBarcodeAsync(ILatticeSet<Product> products)
    {
        var update = products.CreateUpdate(1L);
        update.SetRemove("Barcodes", "4006381333931");
        update.SetAdd("Barcodes", "4006381333948");
        await update.CommitAsync();

        var byBarcode = products.Index("ByBarcode");

        Console.WriteLine($"The old barcode: {Describe(byBarcode.Find(IndexKey.Equal("4006381333931")))}");
        Console.WriteLine($"The new barcode: {Describe(byBarcode.Find(IndexKey.Equal("4006381333948")))}");
    }

    // What a search box asks at every letter: each word typed so far begins a word of the product, in any order. Equal finds
    // whole words only. The longest word is searched, since it is likely to match the fewest, and the others are conditions on
    // the same index. The page has the first twenty, and Count says how many there are and copies none of them. When no word
    // is left, do not search: StartsWith("") finds every product that has one.
    private static void FindWhileTyping(ILatticeSet<Product> products)
    {
        const string Typed = "HE scr";
        var byWord = products.Index("ByWord");
        string[] words = [.. Typed.Split(' ', StringSplitOptions.RemoveEmptyEntries).OrderByDescending(word => word.Length)];
        var longest = IndexKey.StartsWith(words[0]);
        var others = words[1..].Select(word => byWord.Condition(IndexKey.StartsWith(word))).ToArray();
        var page = byWord.Find(longest, new LatticeFindOptions { Limit = 20 }, others);
        var found = byWord.Count(longest, others);

        Console.WriteLine($"\"{Typed}\": {found} found, {Describe(page.Items)}");
    }

    private static async Task FillAsync(ILatticeSet<Product> products)
    {
        await products.InsertAsync(new Product
        {
            Id = 1,
            Kind = "screw",
            Name = "Hex screw M4 x 20",
            Barcodes = ["4006381333931", "5901234123457"],
            Words = ["hex", "screw", "M4", "steel"],
            Characteristics = [new() { Feature = Material, Text = "steel" }, new() { Feature = Diameter, Number = 4 }, new() { Feature = Length, Number = 20 }],
            Prices = new() { ["EUR"] = 12.50m, ["PLN"] = 54 },
        });
        await products.InsertAsync(new Product
        {
            Id = 2,
            Kind = "screw",
            Name = "Brass screw M6 x 4",
            Barcodes = ["4012345678901"],
            Words = ["brass", "screw", "M6"],
            Characteristics = [new() { Feature = Material, Text = "brass" }, new() { Feature = Diameter, Number = 6 }, new() { Feature = Length, Number = 4 }],
            Prices = new() { ["EUR"] = 18 },
        });
        await products.InsertAsync(new Product
        {
            Id = 3,
            Kind = "key",
            Name = "Hex key set",
            Barcodes = ["7612345678900"],
            Words = ["hex", "key", "set", "steel"],
            Characteristics = [new() { Feature = Material, Text = "steel" }],
            Prices = new() { ["EUR"] = 24, ["PLN"] = 15 },
        });
    }

    private static string Describe(IEnumerable<Product> products)
    {
        var names = products.Select(product => product.Name).ToList();

        return names.Count == 0 ? "none" : string.Join(", ", names);
    }
}
