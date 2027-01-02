using Moltaro.Lattice.Tests.Indexes.Walk;
using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith;

// The empty text begins every text and no null (IndexKey.StartsWith): a null stands after every value of an index, beside the
// last of those found.
public sealed class EmptyBeginningTests
{
    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Empty_beginning_finds_every_value_of_a_field_and_no_null_in_both_directions()
    {
        await using var database = await WalkSchema.OpenWithAsync("Utf8",
        [
            WalkRows.Of(1, a: 1, b: null), WalkRows.Of(2, a: 1, b: "\uFFFF"), WalkRows.Of(3, a: 1, b: ""), WalkRows.Of(4, a: 1, b: "b"),
            WalkRows.Of(5, a: 2, b: null), WalkRows.Of(6, a: 2, b: "b"), WalkRows.Of(7, a: null, b: "c"), WalkRows.Of(8, a: null, b: null),
            WalkRows.Of(9, a: 3, b: null),
        ]);
        var byAB = database.Set<Row>().Index("ByAB");

        ExpectFound(byAB, IndexKey.Equal<int?>(1).ThenStartsWith(""), [3, 4, 2]);
        ExpectFound(byAB, IndexKey.Equal<int?>(2).ThenStartsWith(""), [6]);
        ExpectFound(byAB, IndexKey.Equal<int?>(3).ThenStartsWith(""), []);
        ExpectFound(byAB, IndexKey.Equal<int?>(null).ThenStartsWith(""), [7]);
        ExpectFound(byAB, IndexKey.In<int?>([null, 2, 1, 3]).ThenStartsWith(""), [3, 4, 2, 6, 7]);

        // As a condition of a search that meets the nulls.
        var withB = byAB.Condition(IndexKey.In<int?>([null, 1, 2, 3]).ThenStartsWith(""));
        var byA = database.Set<Row>().Index("ByA");

        Assert.Equal([2L, 3L, 4L, 6L, 7L], byA.Find(IndexKey.All, withB).Select(row => row.Id).Order());
        Assert.Equal(5, byA.Count(IndexKey.All, withB));

        // A page cut before the null, which is no further match.
        var last = byAB.Find(IndexKey.Equal<int?>(1).ThenStartsWith(""), new LatticeFindOptions { Offset = 2, Limit = 1 });

        Assert.Equal((2L, false), (Assert.Single(last.Items).Id, last.HasMore));
    }

    // One shelf has a null beside a text, one a null alone, and one no member.
    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Empty_beginning_finds_every_entity_that_has_a_member_with_a_value()
    {
        await using var database = await TestDatabases.OpenMasterAsync(ShelfAccess.Of("Exact").Compile("Utf8"));
        var shelves = database.Set<Shelf<string, string>>();

        await shelves.InsertAsync(new Shelf<string, string> { Id = 1, Elements = [null!, "b", "a"] });
        await shelves.InsertAsync(new Shelf<string, string> { Id = 2, Elements = [null!] });
        await shelves.InsertAsync(new Shelf<string, string> { Id = 3, Elements = [] });
        await shelves.InsertAsync(new Shelf<string, string> { Id = 4, Elements = [""] });
        await shelves.InsertAsync(new Shelf<string, string> { Id = 5, Elements = ["aa", null!] });

        var byElement = shelves.Index("ByElement");

        Assert.Equal([4L, 1L, 5L], byElement.Find(IndexKey.StartsWith("")).Select(shelf => shelf.Id));
        Assert.Equal([1L, 5L, 4L], byElement.Find(IndexKey.StartsWith(""), new LatticeFindOptions { Reverse = true }).Items.Select(shelf => shelf.Id));
        Assert.Equal(3, byElement.Count(IndexKey.StartsWith("")));
        Assert.Equal([1L, 4L, 5L], shelves.Index("ByRow").Find(IndexKey.All, byElement.Condition(IndexKey.StartsWith(""))).Select(shelf => shelf.Id).Order());
    }

    private static void ExpectFound(ILatticeIndex<Row> index, IndexKey key, long[] ids)
    {
        Assert.Equal(ids, index.Find(key).Select(row => row.Id));
        Assert.Equal(ids.Reverse(), index.Find(key, new LatticeFindOptions { Reverse = true }).Items.Select(row => row.Id));
        Assert.Equal(ids.Length, index.Count(key));
    }
}
