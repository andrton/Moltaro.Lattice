using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith;

// What a person types into the search box of a catalog, before the word is complete: the products that have a word, a barcode
// or a characteristic that begins with it, and how many they are (CatalogSchema).
public sealed class BeginningOfAWordTests
{
    private const int Material = 1;
    private const int Coating = 2;

    [Fact]
    public async Task Product_is_found_by_the_beginning_of_any_of_its_words_in_any_case()
    {
        await using var database = await OpenAsync();

        ExpectFound(database, "ByWord", IndexKey.StartsWith("scr"), [1, 3, 4]);
        ExpectFound(database, "ByWord", IndexKey.StartsWith("SCREW"), [1, 3, 4]);
        ExpectFound(database, "ByWord", IndexKey.StartsWith("Screws"), [3]);
        ExpectFound(database, "ByWord", IndexKey.StartsWith("screwdrivers"), []);
        ExpectFound(database, "ByWord", IndexKey.StartsWith("crew"), []);
        ExpectFound(database, "ByWord", IndexKey.All.ThenStartsWith("hex"), [1, 2, 4]);
    }

    [Fact]
    public async Task Products_are_found_in_which_each_typed_word_begins_a_word_in_whatever_order_they_are_typed()
    {
        await using var database = await OpenAsync();
        var byWord = database.Set<Product>().Index("ByWord");
        var hex = byWord.Condition(IndexKey.StartsWith("hex"));
        var scr = byWord.Condition(IndexKey.StartsWith("SCR"));
        var st = byWord.Condition(IndexKey.StartsWith("st"));

        Assert.Equal([1L, 4L], Ids(byWord.Find(IndexKey.StartsWith("scr"), hex)));
        Assert.Equal([1L, 4L], Ids(byWord.Find(IndexKey.StartsWith("hex"), scr)));
        Assert.Equal(2, byWord.Count(IndexKey.StartsWith("hex"), scr));
        Assert.Equal([1L], Ids(byWord.Find(IndexKey.StartsWith("st"), hex, scr)));
        Assert.Equal(1, byWord.Count(IndexKey.StartsWith("scr"), st, hex));
        Assert.Equal(0, byWord.Count(IndexKey.StartsWith("bolt"), hex, scr, st));
    }

    [Fact]
    public async Task Barcode_finds_its_product_from_the_first_digits_typed_until_one_too_many()
    {
        await using var database = await OpenAsync();
        const string Code = "4006381333931";

        ExpectFound(database, "ByBarcode", IndexKey.StartsWith("4006381"), [1, 3]);

        for (var typed = "40063813".Length; typed <= Code.Length; typed++)
        {
            ExpectFound(database, "ByBarcode", IndexKey.StartsWith(Code[..typed]), [1]);
        }

        ExpectFound(database, "ByBarcode", IndexKey.StartsWith(Code + "0"), []);
    }

    // The fourth product is of stainless steel, and zinc is the coating of the first, not its material.
    [Fact]
    public async Task Beginning_after_a_value_or_a_set_is_asked_of_the_same_member()
    {
        await using var database = await OpenAsync();

        ExpectFound(database, "ByText", IndexKey.Equal(Material).ThenStartsWith("st"), [1, 2, 4]);
        ExpectFound(database, "ByText", IndexKey.Equal(Material).ThenStartsWith("ste"), [1, 2]);
        ExpectFound(database, "ByText", IndexKey.Equal(Material).ThenStartsWith("zi"), []);
        ExpectFound(database, "ByText", IndexKey.Equal(Coating).ThenStartsWith("zi"), [1]);
        ExpectFound(database, "ByText", IndexKey.In<int>([Material, Coating]).ThenStartsWith("zi"), [1]);
        ExpectFound(database, "ByText", IndexKey.In<int>([Coating, Material]).ThenStartsWith("b"), [3]);
    }

    [Fact]
    public async Task Beginning_of_the_first_field_finds_every_value_of_the_fields_after_it()
    {
        await using var database = await OpenAsync();

        ExpectFound(database, "ByKindAndNumber", IndexKey.StartsWith("screw"), [1, 3, 4]);
        ExpectFound(database, "ByKindAndNumber", IndexKey.StartsWith("screwd"), [4]);
        ExpectFound(database, "ByKindAndNumber", IndexKey.StartsWith("Screw"), []);
    }

    // In the order of the index: scratched of the third, screw of the first, screwdriver of the fourth, Screws of the third.
    [Fact]
    public async Task Product_with_several_words_that_begin_so_comes_once_at_the_first_of_them_in_the_direction_of_the_search()
    {
        await using var database = await OpenAsync();
        var byWord = database.Set("Product").Index("ByWord");

        Assert.Equal([3L, 1L, 4L], byWord.Find(IndexKey.StartsWith("scr")).Select(product => product["Id"]));
        Assert.Equal([3L, 4L, 1L], byWord.Find(IndexKey.StartsWith("scr"), new LatticeFindOptions { Reverse = true }).Items.Select(product => product["Id"]));
        Assert.Equal(3, byWord.Count(IndexKey.StartsWith("scr")));

        var first = byWord.Find(IndexKey.StartsWith("scr"), new LatticeFindOptions { Limit = 2 });
        var second = byWord.Find(IndexKey.StartsWith("scr"), new LatticeFindOptions { Offset = 2, Limit = 2 });

        Assert.Equal([3L, 1L], first.Items.Select(product => product["Id"]));
        Assert.True(first.HasMore);
        Assert.Equal([4L], second.Items.Select(product => product["Id"]));
        Assert.False(second.HasMore);
    }

    // A condition looks at the words where they lie, one after the other, until one begins so.
    [Fact]
    public async Task Condition_finds_a_product_of_many_words_by_the_beginning_of_any_of_them()
    {
        await using var database = await OpenAsync();
        string[] words = [.. Enumerable.Range(0, 20).Select(place => $"{(char)('a' + place)}-word")];
        await database.Set<Product>().InsertAsync(new Product { Id = 6, Kind = "nail", Words = [.. words], Characteristics = [new() { Feature = Material }] });
        var byWord = database.Set<Product>().Index("ByWord");
        var byKind = database.Set<Product>().Index("ByKindAndNumber");

        foreach (var word in words)
        {
            Assert.Equal([6L], Ids(byKind.Find(IndexKey.Equal("nail"), byWord.Condition(IndexKey.StartsWith(word[..3])))));
        }

        Assert.Empty(byKind.Find(IndexKey.Equal("nail"), byWord.Condition(IndexKey.StartsWith("z-w"))));
    }

    // Through the class, by name and the other way round, and counted.
    private static void ExpectFound(ILatticeDatabase database, string index, IndexKey key, long[] ids)
    {
        var byClass = database.Set<Product>().Index(index);
        var byName = database.Set("Product").Index(index);

        Assert.Equal(ids, Ids(byClass.Find(key)));
        Assert.Equal(ids, byName.Find(key).Select(product => product.Get<long>("Id")).Order());
        Assert.Equal(ids, Ids(byClass.Find(key, new LatticeFindOptions { Reverse = true }).Items));
        Assert.Equal((ids.Length, ids.Length), (byClass.Count(key), byName.Count(key)));
    }

    private static IEnumerable<long> Ids(IEnumerable<Product> found) => found.Select(product => product.Id).Order();

    // The fourth product has no barcode, and the fifth has no members at all. The coating of the third is not said.
    private static async Task<ILatticeDatabase> OpenAsync()
    {
        var database = await TestDatabases.OpenMasterAsync(CatalogSchema.Schema);
        Product[] products =
        [
            new()
            {
                Id = 1, Kind = "screw", Words = ["Hex", "Screw", "steel"], Barcodes = ["4006381333931", "5901234123457"],
                Characteristics = [new() { Feature = Material, Text = "steel" }, new() { Feature = Coating, Text = "zinc" }],
            },
            new() { Id = 2, Kind = "bolt", Words = ["hex", "bolt", "steel"], Barcodes = ["7613032620033"], Characteristics = [new() { Feature = Material, Text = "steel" }] },
            new()
            {
                Id = 3, Kind = "screw", Words = ["Screws", "scratched", "brass"], Barcodes = ["4006381000000"],
                Characteristics = [new() { Feature = Material, Text = "brass" }, new() { Feature = Coating }],
            },
            new() { Id = 4, Kind = "screwdriver", Words = ["screwdriver", "hexagonal"], Characteristics = [new() { Feature = Material, Text = "stainless steel" }] },
            new() { Id = 5, Kind = "screw" },
        ];

        foreach (var product in products)
        {
            await database.Set<Product>().InsertAsync(product);
        }

        return database;
    }
}
