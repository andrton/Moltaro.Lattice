using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// The cost of a condition over members (docs/decisions/index-access.md, "Cost of a search"): the ends of its key are written
// once for an entity the search looks at, and every member is compared with what was written.
public sealed class EndsOfAConditionTests
{
    private const long Common = 7;

    public static TheoryData<string, int> Cases => new MatrixTheoryData<string, int>(["a value", "a set of one value", "a range"], [1, 20, 200]);

    [Theory(Skip = SkipReason.MemberIndexes)]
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

        foreach (var index in database.Parts!.Tables.Stored(1).MemberIndexes)
        {
            index.EndsWritten = () => written++;
        }

        // No member meets the condition, so that each is compared.
        Assert.Empty(shelves.Index("ByElement").Find(IndexKey.Equal(Common), shelves.Index("ByLineAndNote").Condition(key)));
        Assert.Equal(Shelves, written);
    }
}
