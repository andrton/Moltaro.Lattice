using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Search;

// What a person asks a catalog: a product is found by any of its barcodes, words, characteristics and prices, once, and the
// values of one key are those of one member (CatalogSchema).
public sealed class FoundByAMemberTests
{
    private const int Material = 1;
    private const int Coating = 2;
    private const int Diameter = 3;

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Product_is_found_by_each_of_its_barcodes_by_name_and_through_a_class_and_by_no_other()
    {
        await using var database = await OpenAsync();

        foreach (var code in new[] { "4006381333931", "4006381333948", "5901234123457" })
        {
            ExpectFound(database, "ByBarcode", IndexKey.Equal(code), [1]);
        }

        ExpectFound(database, "ByBarcode", IndexKey.Equal("400638133393"), []);
        ExpectFound(database, "ByBarcode", IndexKey.Equal("7613032620033"), [2]);
        ExpectFound(database, "ByWord", IndexKey.Equal("SCREW"), [1, 3]);
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Product_found_by_several_of_its_members_comes_once()
    {
        await using var database = await OpenAsync();

        ExpectFound(database, "ByBarcode", IndexKey.In<string>(["5901234123457", "4006381333948", "none", "4006381333931"]), [1]);
        ExpectFound(database, "ByBarcode", IndexKey.All.Range(IndexBound.Inclusive("4"), IndexBound.Exclusive("6")), [1]);
        ExpectFound(database, "ByPrice", IndexKey.In<string>(["EUR", "USD"]), [1, 2, 3]);
        ExpectFound(database, "ByBarcode", IndexKey.All, [1, 2]);
    }

    // The first product is of steel with a coating of zinc, so no one characteristic of it is a material of zinc.
    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Values_of_one_key_are_compared_with_one_member()
    {
        await using var database = await OpenAsync();

        ExpectFound(database, "ByText", IndexKey.Equal(Material, "steel"), [1, 2]);
        ExpectFound(database, "ByText", IndexKey.Equal(Coating, "zinc"), [1]);
        ExpectFound(database, "ByText", IndexKey.Equal(Material, "zinc"), [3]);
        ExpectFound(database, "ByText", IndexKey.Equal(Coating, "steel"), []);
        ExpectFound(database, "ByPrice", IndexKey.Equal("EUR").Range(IndexBound.Inclusive(10), IndexBound.Inclusive(20)), [1]);
        ExpectFound(database, "ByPrice", IndexKey.Equal("USD").Range(IndexBound.Inclusive(10), IndexBound.Inclusive(20)), [3]);
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Field_of_the_product_stands_beside_the_fields_of_a_member_in_one_key()
    {
        await using var database = await OpenAsync();

        ExpectFound(database, "ByKindAndNumber", IndexKey.Equal("screw", Diameter, 4), [1, 3]);
        ExpectFound(database, "ByKindAndNumber", IndexKey.Equal("bolt", Diameter, 4), [2]);
        ExpectFound(database, "ByKindAndNumber", IndexKey.Equal("screw"), [1, 3]);
        ExpectFound(database, "ByKindAndNumber", IndexKey.Equal("screw", Diameter).Range(IndexBound.Exclusive(4), null), [3]);
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Key_and_condition_are_met_by_two_members_or_by_the_same_one()
    {
        await using var database = await OpenAsync();
        var products = database.Set<Product>();
        var steel = products.Index("ByText").Condition(IndexKey.Equal(Material, "steel"));
        var zinc = products.Index("ByText").Condition(IndexKey.Equal(Coating, "zinc"));
        var screws = products.Index("ByKindAndNumber").Find(IndexKey.Equal("screw", Diameter, 4), steel);

        Assert.Equal([1L], screws.Select(product => product.Id));
        Assert.Equal([1L], products.Index("ByText").Find(IndexKey.Equal(Material, "steel"), steel, zinc).Select(product => product.Id));
        Assert.Equal([1L, 2L], products.Index("ByText").Find(IndexKey.Equal(Material, "steel"), steel).Select(product => product.Id).Order());
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Two_and_three_conditions_return_the_products_that_meet_every_one()
    {
        await using var database = await OpenAsync();
        var products = database.Set("Product");
        var byWord = products.Index("ByWord");
        var hex = byWord.Condition(IndexKey.Equal("hex"));
        var steel = products.Index("ByText").Condition(IndexKey.Equal(Material, "steel"));
        var cheap = products.Index("ByPrice").Condition(IndexKey.Equal("EUR").Range(null, IndexBound.Exclusive(12)));

        Assert.Equal([1L, 2L], Ids(byWord.Find(IndexKey.All, hex, steel)));
        Assert.Equal([1L], Ids(byWord.Find(IndexKey.Equal("screw"), hex, steel, cheap)));
        Assert.Equal([2L], Ids(byWord.Find(IndexKey.Equal("bolt"), hex, steel)));
        Assert.Empty(byWord.Find(IndexKey.Equal("bolt"), hex, steel, cheap));

        static IEnumerable<object?> Ids(IEnumerable<LatticeRecord> found) => found.Select(product => product["Id"]).Order();
    }

    // The third product has no barcode, and the fourth has no member at all.
    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Entity_without_members_is_found_by_no_key_of_the_index_the_whole_one_included()
    {
        await using var database = await OpenAsync();
        await database.Set<Product>().InsertAsync(new Product { Id = 4, Kind = "screw" });

        ExpectFound(database, "ByBarcode", IndexKey.All, [1, 2]);
        ExpectFound(database, "ByKindAndNumber", IndexKey.Equal("screw"), [1, 3]);
        ExpectFound(database, "ByKindAndNumber", IndexKey.All, [1, 2, 3]);
        ExpectFound(database, "ByPrice", IndexKey.All, [1, 2, 3]);
        Assert.NotNull(database.Set<Product>().Get(4L));
    }

    // The barcodes of the first lie before and after that of the second.
    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Entity_comes_at_the_first_of_its_matching_members_in_the_direction_of_the_search()
    {
        await using var database = await TestDatabases.OpenMasterAsync(CatalogSchema.Schema);
        var products = database.Set<Product>();
        await products.InsertAsync(new Product { Id = 1, Barcodes = ["1", "9"] });
        await products.InsertAsync(new Product { Id = 2, Barcodes = ["5"] });
        await products.InsertAsync(new Product { Id = 3, Barcodes = ["6", "7"] });
        var byBarcode = products.Index("ByBarcode");

        Assert.Equal([1L, 2L, 3L], byBarcode.Find(IndexKey.All).Select(product => product.Id));
        Assert.Equal([1L, 3L, 2L], byBarcode.Find(IndexKey.All, new LatticeFindOptions { Reverse = true }).Items.Select(product => product.Id));
        Assert.Equal([2L, 3L, 1L], byBarcode.Find(IndexKey.All.Range(IndexBound.Exclusive("1"), null)).Select(product => product.Id));
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Returned_product_has_all_its_members_and_is_a_copy()
    {
        await using var database = await OpenAsync();
        var byBarcode = database.Set<Product>().Index("ByBarcode");
        var found = Assert.Single(byBarcode.Find(IndexKey.Equal("4006381333948")));

        Assert.Equal(["4006381333931", "4006381333948", "5901234123457"], found.Barcodes.Order());
        Assert.Equal(3, found.Characteristics.Count);
        found.Barcodes.Clear();

        Assert.Equal(3, Assert.Single(byBarcode.Find(IndexKey.Equal("4006381333948"))).Barcodes.Count);
    }

    // Several products can have a barcode, since such an index is never unique.
    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Read_of_the_one_entity_of_a_key_is_refused()
    {
        await using var database = await OpenAsync();

        Assert.Contains("ByBarcode", Assert.Throws<ArgumentException>(() => database.Set<Product>().Index("ByBarcode").Get(IndexKey.Equal("4006381333931"))).Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => database.Set("Product").Index("ByBarcode").Get(IndexKey.Equal("4006381333931")));
    }

    private static void ExpectFound(ILatticeDatabase database, string index, IndexKey key, long[] ids)
    {
        Assert.Equal(ids, database.Set<Product>().Index(index).Find(key).Select(product => product.Id).Order());
        Assert.Equal(ids, database.Set("Product").Index(index).Find(key).Select(product => product.Get<long>("Id")).Order());
        Assert.Equal(ids, database.Set<Product>().Index(index).Find(key, new LatticeFindOptions { Reverse = true }).Items.Select(product => product.Id).Order());
    }

    // A steel screw, a steel bolt and a screw of zinc, each written once by name and once through its class.
    private static async Task<ILatticeDatabase> OpenAsync()
    {
        var database = await TestDatabases.OpenMasterAsync(CatalogSchema.Schema);

        await database.Set<Product>().InsertAsync(new Product
        {
            Id = 1,
            Kind = "screw",
            Barcodes = ["4006381333931", "4006381333948", "5901234123457"],
            Words = ["Hex", "Screw"],
            Characteristics =
            [
                new Characteristic { Feature = Material, Text = "steel" }, new Characteristic { Feature = Coating, Text = "zinc" }, new Characteristic { Feature = Diameter, Number = 4 },
            ],
            Prices = new() { ["EUR"] = 10, ["USD"] = 21 },
        });
        await database.Set<Product>().InsertAsync(new Product
        {
            Id = 2,
            Kind = "bolt",
            Barcodes = ["7613032620033"],
            Words = ["hex", "bolt"],
            Characteristics = [new Characteristic { Feature = Diameter, Number = 4.0m }, new Characteristic { Feature = Material, Text = "steel" }],
            Prices = new() { ["EUR"] = 25 },
        });

        var characteristic = database.Schema.OwnedTypes.Single();
        await database.Set("Product").InsertAsync(new LatticeRecord(database.Set("Product").EntityType)
        {
            ["Id"] = 3L,
            ["Kind"] = "screw",
            ["Barcodes"] = Array.Empty<string>(),
            ["Words"] = new[] { "screw" },
            ["Characteristics"] = new[]
            {
                new LatticeOwnedValue(characteristic) { ["Feature"] = Material, ["Text"] = "zinc" },
                new LatticeOwnedValue(characteristic) { ["Feature"] = Diameter, ["Number"] = 4m },
                new LatticeOwnedValue(characteristic) { ["Feature"] = Diameter, ["Number"] = 5m },
            },
            ["Prices"] = new Dictionary<string, decimal> { ["EUR"] = 30, ["USD"] = 20 },
        });

        return database;
    }
}
