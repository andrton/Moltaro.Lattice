using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// An entry is a hint: an entity met by one whose member a write has taken away is not returned at the place of that entry,
// though another of its members matches too. It comes at the place of the one it keeps, or not at all. The write comes at
// the first root the search takes, after the walk met its entry (EngineDatabase.ArmReadSwitch).
public sealed class MembersThatGoDuringAWalkTests
{
    private const long Changed = 1;
    private const long Beside = 2;

    // The entity that changes, before and after; the other one has the member 7. The ids expected forward and in reverse.
    public static TheoryData<string, long[], long[], long[], long[]> Cases => new()
    {
        { "all", [5, 9], [9], [Beside, Changed], [Changed, Beside] },
        { "all", [5, 9], [5], [Changed, Beside], [Beside, Changed] },
        { "0 to 10", [5, 9, 20], [20], [Beside], [Beside] },
        // In reverse too: before its first match the walk has no place to go on from, so it begins again and meets the new member 9.
        { "0 to 10", [5], [5, 9], [Changed, Beside], [Changed, Beside] },
        { "5 and 9", [5, 9], [9], [Changed], [Changed] },
        { "5", [5, 9], [9], [], [] },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Entity_whose_member_goes_as_a_step_comes_to_it_is_returned_at_the_member_it_keeps_or_not_at_all(
        string searched, long[] before, long[] after, long[] forward, long[] reverse)
    {
        var key = searched switch
        {
            "all" => IndexKey.All,
            "0 to 10" => IndexKey.All.Range(IndexBound.Inclusive(0), IndexBound.Inclusive(10)),
            "5 and 9" => IndexKey.In<long>([5, 9]),
            _ => IndexKey.Equal(5),
        };

        foreach (var index in new[] { "ByElement", "ByMember" })
        {
            Assert.Equal(forward, await FoundWhileItChangesAsync(before, after, shelves => [.. shelves.Index(index).Find(key)]));
            Assert.Equal(forward, await FoundWhileItChangesAsync(before, after, shelves => shelves.Index(index).Find(key, new LatticeFindOptions()).Items));
            Assert.Equal(reverse, await FoundWhileItChangesAsync(before, after, shelves => shelves.Index(index).Find(key, new LatticeFindOptions { Reverse = true }).Items));
        }
    }

    // The entity has the member of the condition when the search begins, and not in the state it would be returned in.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Entity_whose_member_of_a_condition_goes_as_a_step_comes_to_it_is_not_returned(bool reverse)
    {
        var found = await FoundWhileItChangesAsync([5, 9], [5], shelves =>
            shelves.Index("ByElement").Find(IndexKey.In<long>([5, 7]), new LatticeFindOptions { Reverse = reverse }, shelves.Index("ByMember").Condition(IndexKey.Equal(9))).Items);

        Assert.Empty(found);
    }

    private static async Task<IEnumerable<long>> FoundWhileItChangesAsync(long[] before, long[] after, Func<ILatticeSet<Shelf<long, long?>>, IReadOnlyList<Shelf<long, long?>>> search)
    {
        await using var database = await EngineMaster.OpenAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var shelves = database.Set<Shelf<long, long?>>();
        var written = false;
        var taken = false;

        await shelves.InsertAsync(Of(Changed, before));
        await shelves.InsertAsync(Of(Beside, [7]));
        database.ArmReadSwitch(_ =>
        {
            taken = true;
            written = OwnThread.Run(() => shelves.ReplaceAsync(Of(Changed, after))).Wait(TestWait.Bound);
        });

        var found = search(shelves);

        Assert.True(taken, "The search took no root.");
        Assert.True(written, $"The replace did not end within {TestWait.Bound} beside the search.");

        return found.Select(shelf => shelf.Id);
    }

    private static Shelf<long, long?> Of(long id, long[] members) => new() { Id = id, Elements = [.. members], Members = [.. members] };
}
