using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Writes;

// After a write an entity is found by the members of its new state and by no other: a replace, a partial update of the
// collection or of a field that stands beside the members in the key, a batch and a delete.
public sealed class FoundAfterAWriteTests
{
    private const int Diameter = 3;
    private const int Length = 4;

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Replaced_product_is_found_by_the_barcodes_it_has_and_not_by_those_it_lost()
    {
        await using var database = await OpenAsync(Screw(1, "a", "b", "c"), Screw(2, "b"));
        var products = database.Set<Product>();

        await products.ReplaceAsync(Screw(1, "b", "d"));

        ExpectFound(products, "ByBarcode", IndexKey.Equal("a"), []);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("b"), [1, 2]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("c"), []);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("d"), [1]);

        await products.ReplaceAsync(Screw(1));
        ExpectFound(products, "ByBarcode", IndexKey.All, [2]);
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Partial_update_of_a_collection_changes_by_which_members_the_product_is_found()
    {
        await using var database = await OpenAsync(Screw(1, "a", "b"), Screw(2, "c"));
        var products = database.Set<Product>();
        var characteristic = database.Schema.OwnedTypes.Single();

        await UpdateAsync(products, 1, update =>
        {
            update.SetAdd("Barcodes", "c");
            update.SetRemove("Barcodes", "a");
            update.MapSet("Prices", "EUR", 12m);
            update.MapSet("Prices", "USD", 14m);
            update.ListAppend("Characteristics", new LatticeOwnedValue(characteristic) { ["Feature"] = Length, ["Number"] = 30m });
        });

        ExpectFound(products, "ByBarcode", IndexKey.Equal("a"), []);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("b"), [1]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("c"), [1, 2]);
        ExpectFound(products, "ByPrice", IndexKey.Equal("EUR", 10), [2]);
        ExpectFound(products, "ByPrice", IndexKey.Equal("EUR", 12), [1]);
        ExpectFound(products, "ByPrice", IndexKey.Equal("USD"), [1]);
        ExpectFound(products, "ByKindAndNumber", IndexKey.Equal("screw", Length, 30), [1]);

        await UpdateAsync(products, 1, update =>
        {
            update.MapRemove("Prices", "EUR");
            update.ListRemove("Characteristics", 0);
        });

        ExpectFound(products, "ByPrice", IndexKey.Equal("EUR"), [2]);
        ExpectFound(products, "ByKindAndNumber", IndexKey.Equal("screw", Diameter, 4), [2]);
        ExpectFound(products, "ByKindAndNumber", IndexKey.Equal("screw", Length, 30), [1]);
    }

    // No member changes; the kind stands before them in the key.
    [Theory(Skip = SkipReason.MemberIndexes)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_value_in_a_field_of_the_product_that_stands_in_the_key_moves_it_for_every_member(bool byUpdate)
    {
        await using var database = await OpenAsync(Screw(1, "a"), Screw(2, "b"));
        var products = database.Set<Product>();

        if (byUpdate)
        {
            await UpdateAsync(products, 1, update => update.Assign("Kind", "bolt"));
        }
        else
        {
            var bolt = Screw(1, "a");
            bolt.Kind = "bolt";
            await products.ReplaceAsync(bolt);
        }

        foreach (var (feature, number) in new[] { (Diameter, 4m), (Length, 20m) })
        {
            ExpectFound(products, "ByKindAndNumber", IndexKey.Equal("bolt", feature, number), [1]);
            ExpectFound(products, "ByKindAndNumber", IndexKey.Equal("screw", feature, number), [2]);
        }

        ExpectFound(products, "ByKindAndNumber", IndexKey.Equal("screw"), [2]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("a"), [1]);
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Partial_update_of_a_field_outside_the_key_leaves_the_product_found_by_all_its_members()
    {
        await using var database = await OpenAsync(Screw(1, "a", "b"));
        var products = database.Set<Product>();

        await UpdateAsync(products, 1, update => update.SetAdd("Words", "hex"));

        ExpectFound(products, "ByWord", IndexKey.Equal("hex"), [1]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("a"), [1]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("b"), [1]);
        ExpectFound(products, "ByKindAndNumber", IndexKey.Equal("screw", Length, 20), [1]);
    }

    // Three numbers lie inside the entity itself and take the same place whatever they are; twenty lie outside it.
    [Theory(Skip = SkipReason.MemberIndexes)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(20, false)]
    [InlineData(20, true)]
    public async Task Number_replaced_by_another_in_a_List_of_as_many_is_found_in_its_place(int count, bool byUpdate)
    {
        var access = ShelfAccess.Of("Int64");
        await using var database = await TestDatabases.OpenMasterAsync(access.Compile("Utf8"));
        var shelf = new ShelfRow(1) { Elements = [.. Enumerable.Range(0, count).Select(number => (object)(long)number)] };
        await access.InsertAsync(database, shelf);

        if (byUpdate)
        {
            var update = database.Set("Shelf").CreateUpdate(1L);
            update.ListReplace("Elements", 1, 100L);
            await update.CommitAsync();
        }
        else
        {
            await access.ReplaceAsync(database, shelf with { Elements = [.. shelf.Elements.Select(number => number is 1L ? 100L : number)] });
        }

        var byElement = database.Set("Shelf").Index("ByElement");

        Assert.Empty(byElement.Find(IndexKey.Equal(1)));
        Assert.Single(byElement.Find(IndexKey.Equal(100)));
        Assert.Single(byElement.Find(IndexKey.Equal(0)));
        Assert.Single(byElement.Find(IndexKey.Equal(count - 1)));
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Batch_that_moves_a_barcode_from_one_product_to_another_leaves_it_with_the_second_alone()
    {
        await using var database = await OpenAsync(Screw(1, "a", "b"), Screw(2, "c"));
        var products = database.Set<Product>();
        var batch = database.CreateWriteBatch();

        batch.Replace(Screw(1, "b"));
        batch.Replace(Screw(2, "a", "c"));
        batch.Insert(Screw(3, "d", "b"));
        await batch.CommitAsync();

        ExpectFound(products, "ByBarcode", IndexKey.Equal("a"), [2]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("b"), [1, 3]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("c"), [2]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("d"), [3]);
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Batch_of_every_kind_of_write_leaves_each_product_found_by_the_members_it_then_has()
    {
        await using var database = await OpenAsync(Screw(1, "a"), Screw(2, "b"), Screw(3, "b", "c"));
        var products = database.Set<Product>();
        var batch = database.CreateWriteBatch();
        var update = products.CreateUpdate(1L);

        update.SetAdd("Barcodes", "b");
        update.SetRemove("Barcodes", "a");
        batch.Update(update);
        batch.Delete("Product", 2L);
        batch.Upsert(Screw(3, "c", "d"));
        batch.Insert(Screw(4, "d"));
        await batch.CommitAsync();

        ExpectFound(products, "ByBarcode", IndexKey.Equal("a"), []);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("b"), [1]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("c"), [3]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("d"), [3, 4]);
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Deleted_product_is_found_by_none_of_its_members()
    {
        await using var database = await OpenAsync(Screw(1, "a", "b"), Screw(2, "b"));
        var products = database.Set<Product>();

        await products.DeleteAsync(1L);

        ExpectFound(products, "ByBarcode", IndexKey.All, [2]);
        ExpectFound(products, "ByPrice", IndexKey.All, [2]);
        ExpectFound(products, "ByKindAndNumber", IndexKey.Equal("screw", Diameter, 4), [2]);
        ExpectFound(products, "ByBarcode", IndexKey.Equal("a"), []);
    }

    private static void ExpectFound(ILatticeSet<Product> products, string index, IndexKey key, long[] ids) =>
        Assert.Equal(ids, products.Index(index).Find(key).Select(product => product.Id).Order());

    private static async Task UpdateAsync(ILatticeSet<Product> products, long id, Action<LatticeUpdate> commands)
    {
        var update = products.CreateUpdate(id);
        commands(update);
        await update.CommitAsync();
    }

    private static async Task<ILatticeDatabase> OpenAsync(params Product[] stored)
    {
        var database = await TestDatabases.OpenMasterAsync(CatalogSchema.Schema);

        foreach (var product in stored)
        {
            await database.Set<Product>().InsertAsync(product);
        }

        return database;
    }

    // A screw of 4 by 20 mm for 10 euro, with the barcodes given.
    private static Product Screw(long id, params string[] barcodes) => new()
    {
        Id = id,
        Kind = "screw",
        Barcodes = [.. barcodes],
        Words = ["screw"],
        Characteristics = [new Characteristic { Feature = Diameter, Number = 4 }, new Characteristic { Feature = Length, Number = 20 }],
        Prices = new() { ["EUR"] = 10 },
    };
}
