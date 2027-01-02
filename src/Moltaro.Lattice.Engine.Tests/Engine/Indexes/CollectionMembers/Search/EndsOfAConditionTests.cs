using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// The cost of a condition over members (docs/decisions/index-access.md, "Cost of a search"): the ends of its key are written
// once for an entity the search looks at, and every member is compared with what was written. An entity it rejected is not looked
// at again at the matches that follow, while no write changes the entity.
public sealed class EndsOfAConditionTests
{
    private const long Common = 7;

    public static TheoryData<string, int> Cases => new MatrixTheoryData<string, int>(["a value", "a set of one value", "a range"], [1, 20, 200]);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Ends_of_a_condition_are_written_once_for_an_entity_however_many_members_it_has(string kind, int members)
    {
        const int Shelves = 3;
        await using var database = await EngineMaster.OpenAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var shelves = database.Set<Shelf<long, long?>>();

        for (var id = 1; id <= Shelves; id++)
        {
            await shelves.InsertAsync(new Shelf<long, long?>
            {
                Id = id,
                Elements = [Common],
                Lines = [.. Enumerable.Range(100, members).Select(value => new ShelfLine<long?> { Value = value })],
            });
        }

        var written = 0;
        var key = kind switch
        {
            "a value" => IndexKey.Equal(1_000L),
            "a set of one value" => IndexKey.In<long>([1_000, 1_000]),
            _ => IndexKey.All.Range(IndexBound.Inclusive(1_000L), IndexBound.Exclusive(2_000L)),
        };

        OnEndsWritten(database, () => written++);

        // No member meets the condition, so that each is compared.
        Assert.Empty(shelves.Index("ByElement").Find(IndexKey.Equal(Common), shelves.Index("ByLineAndNote").Condition(key)));
        Assert.Equal(Shelves, written);
    }

    // No other entity has an element between those of one. A search that has 256 entries behind it without a match begins again
    // at the first, once: so the matches of both lie within them, or those of the first alone are more.
    [Theory]
    [InlineData(2, false)]
    [InlineData(120, false)]
    [InlineData(120, true)]
    [InlineData(600, false)]
    [InlineData(600, true)]
    public async Task Condition_is_asked_once_for_an_entity_it_rejects_at_matches_that_follow_each_other(int matches, bool reverse)
    {
        const int Shelves = 2;
        await using var database = await EngineMaster.OpenAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var shelves = database.Set<Shelf<long, long?>>();

        for (var id = 1; id <= Shelves; id++)
        {
            await shelves.InsertAsync(Of(id, matches, member: 1));
        }

        var asked = 0;
        OnEndsWritten(database, () => asked++);

        Assert.Empty(FindWithMember(shelves, 2, reverse));
        Assert.Equal(Shelves, asked);
    }

    // The write comes as the search is about to read the entity at its second match, after the condition rejected it at the first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Entity_that_a_write_makes_match_between_two_matches_of_the_search_is_found(bool reverse)
    {
        await using var database = await EngineMaster.OpenAsync(ShelfAccess.Of("Int64").Compile("Utf8"));
        var shelves = database.Set<Shelf<long, long?>>();
        var written = false;

        await shelves.InsertAsync(Of(1, matches: 5, member: 1));
        database.ArmReadSwitch(_ => database.ArmReadSwitch(_ =>
            written = OwnThread.Run(() => shelves.ReplaceAsync(Of(1, matches: 5, member: 2))).Wait(TestWait.Bound)));

        var found = FindWithMember(shelves, 2, reverse);

        Assert.True(written, $"The replace did not end within {TestWait.Bound} beside the second match.");
        Assert.Equal([1L], found.Select(shelf => shelf.Id));
    }

    private static IReadOnlyList<Shelf<long, long?>> FindWithMember(ILatticeSet<Shelf<long, long?>> shelves, long member, bool reverse) =>
        shelves.Index("ByElement").Find(IndexKey.All, new LatticeFindOptions { Reverse = reverse }, shelves.Index("ByMember").Condition(IndexKey.Equal(member))).Items;

    private static Shelf<long, long?> Of(int id, int matches, long member) => new()
    {
        Id = id,
        Elements = [.. Enumerable.Range(0, matches).Select(match => (id * 1_000L) + match)],
        Members = [member],
    };

    private static void OnEndsWritten(EngineDatabase database, Action action)
    {
        foreach (var index in database.Parts!.Tables.Stored(1).MemberIndexes)
        {
            index.EndsWritten = action;
        }
    }
}
