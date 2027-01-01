using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Search;

// A member that is null, a null field of a member and an absent owned value inside one are found by a search for null. Where
// only the collection, or an owned value before it, can be absent, null is no value of the key and is refused: such an entity
// has no members and is in no index over them.
public sealed class NullMemberTests
{
    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Null_member_is_found_by_null_and_an_absent_or_an_empty_collection_is_not()
    {
        await using var database = await OpenAsync(
            new Shelf<int, int?> { Id = 1, Elements = [5, null], Members = [null], Values = new() { [0] = null } },
            new Shelf<int, int?> { Id = 2, Elements = [5], Members = [5], Values = new() { [0] = 5 } },
            new Shelf<int, int?> { Id = 3, Elements = null },
            new Shelf<int, int?> { Id = 4, Elements = [] });

        foreach (var index in new[] { "ByElement", "ByMember", "ByValue" })
        {
            Assert.Equal([1L], Found(database, index, IndexKey.Equal<int?>(null)));
            Assert.Equal([1L], Found(database, index, IndexKey.Equal<object?>(null)));
            Assert.Equal([1L, 2L], Found(database, index, IndexKey.In<int?>([5, null])).Order());
            Assert.Equal([1L, 2L], Found(database, index, IndexKey.All).Order());
        }

        // A range holds no null.
        Assert.Equal([2L], Found(database, "ByMember", IndexKey.All.Range(IndexBound.Inclusive(0), null)));
        Assert.Equal([2L], Found(database, "ByValue", IndexKey.All.Range(null, IndexBound.Inclusive(5))));
    }

    // The row 7 has a line without a value, the row 8 an absent line, whose value and number are null both.
    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Null_field_of_a_member_and_an_absent_owned_member_are_found_by_null()
    {
        await using var database = await OpenAsync(
            new Shelf<int, int?> { Id = 1, Row = 7, Lines = [new ShelfLine<int?> { Value = null, Number = 2 }, new ShelfLine<int?> { Value = 3, Number = 4 }] },
            new Shelf<int, int?> { Id = 2, Row = 8, Lines = [null, new ShelfLine<int?> { Value = 3, Number = 2 }] });

        Assert.Equal([1L], Found(database, "ByRowAndLine", IndexKey.Equal(7, (int?)null, 2)));
        Assert.Equal([2L], Found(database, "ByRowAndLine", IndexKey.Equal(8, (int?)null, (int?)null)));
        Assert.Empty(Found(database, "ByRowAndLine", IndexKey.Equal(7, (int?)null, (int?)null)));
        Assert.Empty(Found(database, "ByRowAndLine", IndexKey.Equal(8, (int?)null, 2)));
        Assert.Equal([1L, 2L], Found(database, "ByLineAndNote", IndexKey.Equal((int?)null)).Order());
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Absent_owned_value_inside_a_member_and_a_null_inside_it_are_found_by_null_alike()
    {
        await using var database = await OpenAsync(
            new Shelf<int, int?> { Id = 1, Row = 7, Lines = [new ShelfLine<int?> { Number = 2, Inner = null }] },
            new Shelf<int, int?> { Id = 2, Row = 7, Lines = [new ShelfLine<int?> { Number = 2, Inner = new ShelfInner<int?> { Value = null } }] },
            new Shelf<int, int?> { Id = 3, Row = 7, Lines = [new ShelfLine<int?> { Number = 2, Inner = new ShelfInner<int?> { Value = 9 } }] });

        Assert.Equal([1L, 2L], Found(database, "ByInner", IndexKey.Equal(2, 7, (int?)null)).Order());
        Assert.Equal([3L], Found(database, "ByInner", IndexKey.Equal(2, 7, 9)));
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Null_field_of_the_entity_beside_a_member_is_found_by_null()
    {
        await using var database = await OpenAsync(
            new Shelf<int, int?> { Id = 1, Note = null, Lines = [new ShelfLine<int?> { Value = 3 }] },
            new Shelf<int, int?> { Id = 2, Note = "a", Lines = [new ShelfLine<int?> { Value = 3 }] },
            new Shelf<int, int?> { Id = 3, Note = null });

        Assert.Equal([1L], Found(database, "ByLineAndNote", IndexKey.Equal<int, string?>(3, null)));
        Assert.Equal([2L], Found(database, "ByLineAndNote", IndexKey.Equal(3, "a")));
        Assert.Empty(Found(database, "ByLineAndNote", IndexKey.Equal<int?, string?>(null, null)));
    }

    // The key of a Map is never null, and a box that is absent has no lines: neither gives a key a null.
    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Null_is_refused_where_only_the_collection_or_an_owned_value_before_it_can_be_absent()
    {
        await using var database = await OpenAsync(
            new Shelf<int, int?> { Id = 1, Box = null },
            new Shelf<int, int?> { Id = 2, Box = new ShelfBox<int?> { Lines = new() { [0] = new ShelfLine<int?> { Value = null, Number = 1 } } } });

        Assert.Equal([2L], Found(database, "ByBox", IndexKey.All));
        Assert.Equal([2L], Found(database, "ByBox", IndexKey.Equal<int?, int>(null, 1)));
        Assert.Throws<ArgumentException>(() => Found(database, "ByBox", IndexKey.Equal<int?, int?>(null, null)));
        Assert.Throws<ArgumentException>(() => Found(database, "ByKeyed", IndexKey.Equal<int?>(null)));
        Assert.Throws<ArgumentException>(() => database.Set("Shelf").Index("ByKeyed").Condition(IndexKey.In<int?>([1, null])));
    }

    private static List<long> Found(ILatticeDatabase database, string index, IndexKey key)
    {
        List<long> ids = [.. database.Set<Shelf<int, int?>>().Index(index).Find(key).Select(shelf => shelf.Id)];

        Assert.Equal(ids.Order(), database.Set("Shelf").Index(index).Find(key).Select(shelf => shelf.Get<long>("Id")).Order());

        return ids;
    }

    private static async Task<ILatticeDatabase> OpenAsync(params Shelf<int, int?>[] shelves)
    {
        var database = await TestDatabases.OpenMasterAsync(ShelfAccess.Of("Int32").Compile("Utf8"));

        foreach (var shelf in shelves)
        {
            await database.Set<Shelf<int, int?>>().InsertAsync(shelf);
        }

        return database;
    }
}
