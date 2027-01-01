using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Search;

// An entity of which every member matches comes once, however many there are and whatever a page, a direction or a condition
// does with it. The counts lie at the borders of the forms a collection is stored in, packed, hashed and in chunks of 64 KiB,
// and around the 256 entries that a step walks in one round.
public sealed class ManyMembersTests
{
    // Between an entity whose one member comes before all of the large one, and one whose member comes after them.
    private const long Before = 1;
    private const long Large = 2;
    private const long After = 3;
    private const long First = 1_000;

    public static TheoryData<string, int> Cases => new MatrixTheoryData<string, int>(["ByElement", "ByMember", "ByKeyed"], [1, 8, 9, 255, 256, 257, 4_000, 20_000]);

    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(Cases))]
    public async Task Entity_is_found_by_every_member_and_once_when_all_of_them_match(string index, int count)
    {
        await using var database = await OpenAsync(index, count);
        var byMember = database.Set<Shelf<long, long?>>().Index(index);
        var members = IndexKey.All.Range(IndexBound.Inclusive(First), IndexBound.Exclusive(First + count));

        foreach (var member in new[] { First, First + (count / 2), First + count - 1 })
        {
            Assert.Equal([Large], byMember.Find(IndexKey.Equal(member)).Select(shelf => shelf.Id));
        }

        Assert.Empty(byMember.Find(IndexKey.Equal(First + count)));
        Assert.Equal([Large], byMember.Find(members).Select(shelf => shelf.Id));
        Assert.Equal([Large], byMember.Find(IndexKey.In<long>([First + count - 1, First, First + (count / 2)])).Select(shelf => shelf.Id));
        Assert.Equal([Before, Large, After], byMember.Find(IndexKey.All).Select(shelf => shelf.Id));
        Assert.Equal(count, Assert.Single(byMember.Find(members)).Elements!.Count);
    }

    // The large entity lies on either side of the border of a page, and only its members follow it, or others do.
    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(Cases))]
    public async Task Page_counts_an_entity_once_and_HasMore_does_not_see_the_other_members_of_those_returned(string index, int count)
    {
        await using var database = await OpenAsync(index, count);
        var byMember = database.Set<Shelf<long, long?>>().Index(index);

        foreach (var reverse in new[] { false, true })
        {
            long[] all = reverse ? [After, Large, Before] : [Before, Large, After];
            var upToLarge = reverse ? IndexKey.All.Range(IndexBound.Inclusive(First), null) : IndexKey.All.Range(null, IndexBound.Exclusive(First + count));

            for (var offset = 0; offset <= 3; offset++)
            {
                for (var limit = 1; limit <= 3; limit++)
                {
                    Expect(IndexKey.All, all, offset, limit);
                    Expect(upToLarge, all[..2], offset, limit);
                }
            }

            void Expect(IndexKey key, long[] found, int offset, int limit)
            {
                var page = byMember.Find(key, new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit });

                Assert.Equal(found.Skip(offset).Take(limit), page.Items.Select(shelf => shelf.Id));
                Assert.True(page.HasMore == offset + limit < found.Length, $"HasMore is {page.HasMore} at Offset {offset}, Limit {limit}, reverse {reverse}, of {found.Length}.");
            }
        }
    }

    // The row of the large entity is another than that of the two beside it.
    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(Cases))]
    public async Task Condition_that_rejects_an_entity_of_which_every_member_matches_leaves_the_others_and_their_pages(string index, int count)
    {
        await using var database = await OpenAsync(index, count);
        var shelves = database.Set<Shelf<long, long?>>();
        var byMember = shelves.Index(index);
        var others = shelves.Index("ByRow").Condition(IndexKey.Equal(0));
        var large = shelves.Index("ByRow").Condition(IndexKey.Equal(1));

        foreach (var reverse in new[] { false, true })
        {
            long[] kept = reverse ? [After, Before] : [Before, After];

            Assert.Equal(kept, Page(0, null, others).Items.Select(shelf => shelf.Id));
            Assert.Equal([Large], Page(0, null, large).Items.Select(shelf => shelf.Id));
            Assert.Equal((1, true), Counted(Page(0, 1, others)));
            Assert.Equal((1, false), Counted(Page(1, 1, others)));
            Assert.Equal((0, false), Counted(Page(2, 1, others)));
            Assert.Equal((1, false), Counted(Page(0, 1, large)));
            Assert.Equal((0, false), Counted(Page(1, 1, large)));

            LatticeFindResult<Shelf<long, long?>> Page(int offset, int? limit, LatticeIndexCondition<Shelf<long, long?>> condition) =>
                byMember.Find(IndexKey.All, new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit }, condition);
        }

        // The condition is on the members as well: none of them lies before the first.
        var beforeTheFirst = byMember.Condition(IndexKey.All.Range(null, IndexBound.Exclusive(First)));

        Assert.Equal([Before], byMember.Find(IndexKey.All, beforeTheFirst).Select(shelf => shelf.Id));

        static (int, bool) Counted(LatticeFindResult<Shelf<long, long?>> page) => (page.Items.Count, page.HasMore);
    }

    private static async Task<ILatticeDatabase> OpenAsync(string index, int count)
    {
        var database = await TestDatabases.OpenMasterAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var shelves = database.Set<Shelf<long, long?>>();

        await shelves.InsertAsync(Of(After, row: 0, [First + count]));
        await shelves.InsertAsync(Of(Large, row: 1, [.. Enumerable.Range(0, count).Select(member => First + member)]));
        await shelves.InsertAsync(Of(Before, row: 0, [First - 1]));

        return database;

        // The members stand in the collection of the index alone, and in the List for the last assertion on a copy.
        Shelf<long, long?> Of(long id, int row, long[] members) => new()
        {
            Id = id,
            Row = row,
            Elements = [.. members],
            Members = index == "ByMember" ? [.. members] : [],
            Keyed = index == "ByKeyed" ? members.ToDictionary(member => member, _ => 0) : [],
        };
    }
}
