using Moltaro.Lattice.Tests.Indexes.Walk;
using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.Counting;

// How many entities a search finds (ILatticeIndex.Count): as many as Find with the same key and conditions returns, each once,
// whatever their number, on a master and on its child, until the database is closed.
public sealed class CountTests
{
    private const long Limit = 64 * 1024;

    // A step of a search goes over 256 entries at once.
    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(512)]
    [InlineData(513)]
    public async Task Count_is_the_number_of_entities_that_match_the_key_and_every_condition(int matches)
    {
        await using var database = await WalkSchema.OpenAsync("Utf8");

        // Of those with A 1 every third has the B "b". One has an A of 2, one of 3 and two have none.
        await InsertAsync(database, [.. Enumerable.Range(1, matches).Select(id => WalkRows.Of(id, a: 1, b: id % 3 == 0 ? "b" : "other", c: id)),
            WalkRows.Of(1_001, a: 2, b: "b"), WalkRows.Of(1_002, a: 3), WalkRows.Of(1_003), WalkRows.Of(1_004, b: "b")]);

        Expect(database.Set<Row>().Index);
        Expect(database.Set("Row").Index);

        void Expect<TEntity>(Func<string, ILatticeIndex<TEntity>> indexes)
            where TEntity : class
        {
            var (byA, byAB, byABC) = (indexes("ByA"), indexes("ByAB"), indexes("ByABC"));

            Assert.Equal(matches, byA.Count(IndexKey.Equal<int?>(1)));
            Assert.Equal(matches, byABC.Count(IndexKey.Equal<int?>(1)));
            Assert.Equal(matches / 3, byAB.Count(IndexKey.Equal<int?, string>(1, "b")));
            Assert.Equal(matches + 1, byA.Count(IndexKey.All.Range(IndexBound.Inclusive(1), IndexBound.Exclusive(3))));
            Assert.Equal(matches + 1, byA.Count(IndexKey.In<int?>([2, 1, 7, 2])));
            Assert.Equal(matches + 4, byA.Count(IndexKey.All));
            Assert.Equal(2, byA.Count(IndexKey.Equal<int?>(null)));
            Assert.Equal(0, byA.Count(IndexKey.Equal<int?>(9)));
            Assert.Equal(0, byA.Count(IndexKey.In<int?>([])));

            Assert.Equal(matches / 3, byA.Count(IndexKey.Equal<int?>(1), byAB.Condition(IndexKey.In<int?>([1, 2]).ThenEqual("b"))));
            Assert.Equal((matches / 3) + 1, byA.Count(IndexKey.All, byAB.Condition(IndexKey.In<int?>([1, 2]).ThenEqual("b")), byA.Condition(IndexKey.All)));
            Assert.Equal(0, byA.Count(IndexKey.Equal<int?>(1), byA.Condition(IndexKey.Equal<int?>(2))));
            Assert.Equal(0, byA.Count(IndexKey.All, byA.Condition(IndexKey.In<int?>([]))));
        }
    }

    // Each product has the price of 300 currencies, and the first two no barcode.
    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Entity_with_many_matching_members_counts_once()
    {
        await using var database = await TestDatabases.OpenMasterAsync(CatalogSchema.Schema);

        for (var id = 1L; id <= 5; id++)
        {
            await database.Set<Product>().InsertAsync(new Product
            {
                Id = id,
                Barcodes = id <= 2 ? [] : ["1", "2", $"{id}00"],
                Prices = Enumerable.Range(0, 300).ToDictionary(currency => $"currency {currency}", currency => (decimal)(id + currency)),
            });
        }

        var byPrice = database.Set<Product>().Index("ByPrice");
        var byBarcode = database.Set("Product").Index("ByBarcode");

        Assert.Equal(5, byPrice.Count(IndexKey.All));
        Assert.Equal(5, byPrice.Count(IndexKey.All.Range(IndexBound.Inclusive("currency 1"), null)));
        Assert.Equal(5, byPrice.Count(IndexKey.In(["currency 7", "currency 8", "none"])));
        Assert.Equal(5, byPrice.Count(IndexKey.Equal("currency 7")));
        Assert.Equal(3, byPrice.Count(IndexKey.All, database.Set<Product>().Index("ByBarcode").Condition(IndexKey.In(["2", "1"]))));
        Assert.Equal(3, byBarcode.Count(IndexKey.All));
        Assert.Equal(1, byBarcode.Count(IndexKey.Equal("400")));
    }

    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Count_follows_every_write_on_the_master_and_on_a_child_that_loaded_before_them()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(WalkSchema.Utf8);
        var rows = master.Set<Row>();

        await InsertAsync(master, [.. Enumerable.Range(1, 300).Select(id => WalkRows.Of(id, a: 1))]);
        await using var child = await TestDatabases.OpenChildAsync(master);

        await ExpectAsync(ones: 300, twos: 0);
        await rows.InsertAsync(WalkRows.Of(301, a: 1));
        await ExpectAsync(ones: 301, twos: 0);
        await rows.ReplaceAsync(WalkRows.Of(1, a: 2));
        await ExpectAsync(ones: 300, twos: 1);
        await rows.ReplaceAsync(WalkRows.Of(2, a: 1, b: "another"));
        await ExpectAsync(ones: 300, twos: 1);
        await rows.DeleteAsync(3L);
        await ExpectAsync(ones: 299, twos: 1);

        using (var batch = master.CreateWriteBatch())
        {
            batch.Delete("Row", 1L);
            batch.Replace(WalkRows.Of(4, a: 2));
            batch.Insert(WalkRows.Of(5_000, a: 2));
            await batch.CommitAsync();
        }

        await ExpectAsync(ones: 298, twos: 2);

        async Task ExpectAsync(int ones, int twos)
        {
            await child.WaitForPositionAsync(master.Position, TestWait.Bound);

            foreach (var node in new[] { master, child })
            {
                Assert.Equal((ones, twos), (node.Set<Row>().Index("ByA").Count(IndexKey.Equal<int?>(1)), node.Set("Row").Index("ByA").Count(IndexKey.Equal<int?>(2))));
                Assert.Equal(ones + twos, node.Set<Row>().Index("ByABC").Count(IndexKey.All));
            }
        }
    }

    // What the answer of a search by options takes, a count does not, and the keys it remembers it does: those of 2,000 rows fit
    // in the limit and those of 20,000 do not. A count that was refused leaves nothing behind.
    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Count_needs_memory_for_the_keys_it_remembers_and_none_for_the_entities()
    {
        await using var database = await WalkSchema.OpenAsync("Utf8", readMemoryLimit: Limit);
        var note = new string('n', 200);

        await InsertAsync(database, [.. Enumerable.Range(1, 2_000).Select(id => WalkRows.Of(id, a: 1, d: note))]);
        await InsertAsync(database, [.. Enumerable.Range(1, 20_000).Select(id => WalkRows.Of(10_000 + id, a: 2, b: id <= 2_000 ? "b" : null))]);

        var (byA, byAB) = (database.Set<Row>().Index("ByA"), database.Set<Row>().Index("ByAB"));

        ExpectReadMemory(() => byA.Find(IndexKey.Equal<int?>(1), new LatticeFindOptions()));

        for (var turn = 0; turn < 3; turn++)
        {
            Assert.Equal(2_000, byA.Count(IndexKey.Equal<int?>(1)));
            Assert.Equal(2_000, byAB.Count(IndexKey.Equal<int?>(1)));
            ExpectReadMemory(() => byAB.Count(IndexKey.Equal<int?>(2)));
            ExpectReadMemory(() => byA.Count(IndexKey.All));

            // Those that the condition rejects are not remembered.
            Assert.Equal(2_000, byAB.Count(IndexKey.Equal<int?>(2), byAB.Condition(IndexKey.Equal<int?, string>(2, "b"))));
        }
    }

    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Count_after_the_close_is_ObjectDisposedException()
    {
        var database = await WalkSchema.OpenWithAsync("Utf8", [WalkRows.Of(1, a: 1)]);
        var byClass = database.Set<Row>().Index("ByA");
        var byName = database.Set("Row").Index("ByA");

        Assert.Equal((1, 1), (byClass.Count(IndexKey.All), byName.Count(IndexKey.All)));
        await database.CloseAsync();

        Assert.Throws<ObjectDisposedException>(() => byClass.Count(IndexKey.All));
        Assert.Throws<ObjectDisposedException>(() => byName.Count(IndexKey.Equal<int?>(1)));
        Assert.Throws<ObjectDisposedException>(() => byClass.Count(IndexKey.In<int?>([])));
    }

    private static void ExpectReadMemory(Func<object> read)
    {
        var refusal = Assert.Throws<LatticeException>(read);

        Assert.Equal((LatticeErrorEnum.ReadLimitExceeded, LatticeLimitEnum.ReadMemory), (refusal.Error, refusal.Limit));
    }

    private static async Task InsertAsync(ILatticeDatabase database, IReadOnlyList<Row> rows)
    {
        using var batch = database.CreateWriteBatch();

        foreach (var row in rows)
        {
            batch.Insert(row);
        }

        await batch.CommitAsync();
    }
}
