using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// The cost of a condition by the beginning of a text (docs/decisions/index-access.md, "Cost of a search"). Over members its
// ends are written once for an entity, and the look ends at the first member that begins with it. Over a field it is asked once
// for an entity, and not again at every match of one it rejected.
public sealed class ConditionByABeginningTests
{
    private const string Typed = "ſcr";

    private static readonly LatticeSchema Books = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Book",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Title", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                { "Id": 3, "Name": "Pages", "Type": "List", "Element": { "Type": "Int64" } },
                { "Id": 4, "Name": "Words", "Type": "List", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByTitle", "Fields": [2] },
                { "Id": 2, "Name": "ByPage", "Fields": [[3, "Element"]] },
                { "Id": 3, "Name": "ByWord", "Fields": [[4, "Element"]] }
              ]
            }
          ]
        }
        """);

    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(200)]
    public async Task Ends_of_a_beginning_are_written_once_for_an_entity_however_many_members_it_has(int words)
    {
        const int Entities = 3;
        await using var database = await EngineMaster.OpenAsync(Books);

        for (var id = 1; id <= Entities; id++)
        {
            await InsertAsync(database, id, "title", [1], [.. Enumerable.Range(0, words).Select(word => $"SC{word}")]);
        }

        var written = 0;

        foreach (var index in database.Parts!.Tables.Stored(1).MemberIndexes)
        {
            index.EndsWritten = () => written++;
        }

        Assert.Empty(database.Set("Book").Index("ByTitle").Find(IndexKey.Equal("title"), Condition(database, "ByWord", Typed)));
        Assert.Equal(Entities, written);
    }

    // To compare every member takes some 10^9 comparisons for the searches here, minutes, in place of one for each.
    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public Task Look_at_the_members_ends_at_the_first_that_begins_with_the_text() =>
        ExpectEndsSoonAsync(20_000, found: 1, database => Condition(database, "ByWord", Typed), database =>
            InsertAsync(database, 1, "title", [1], ["screw", .. Enumerable.Range(0, 50_000).Select(word => $"word {word}")]));

    // The title differs from the text at its last character, far from its beginning. To compare the two at every page takes minutes.
    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public Task Entity_whose_field_does_not_begin_with_the_text_is_asked_once_however_often_the_search_meets_it()
    {
        var title = new string('t', 70_000);

        return ExpectEndsSoonAsync(100, found: 0, database => Condition(database, "ByTitle", title + "x"), database =>
            InsertAsync(database, 1, title + "y", [.. Enumerable.Range(0, 50_000).Select(page => (long)page)], []));
    }

    private static LatticeIndexCondition<LatticeRecord> Condition(EngineDatabase database, string index, string beginning) =>
        database.Set("Book").Index(index).Condition(IndexKey.StartsWith(beginning));

    // Counts by every page, so that nothing is copied. Each count of a wrong engine ends within seconds, so the loop ends soon
    // after the bound.
    private static async Task ExpectEndsSoonAsync(int counts, int found, Func<EngineDatabase, LatticeIndexCondition<LatticeRecord>> conditionOn, Func<EngineDatabase, Task> insert)
    {
        await using var database = await EngineMaster.OpenAsync(Books);
        await insert(database);
        var byPage = database.Set("Book").Index("ByPage");
        var condition = conditionOn(database);
        using var late = new CancellationTokenSource(TestWait.Bound);
        var counted = 0;

        await OwnThread.Run(() =>
        {
            for (; counted < counts && !late.IsCancellationRequested; counted++)
            {
                Assert.Equal(found, byPage.Count(IndexKey.All, condition));
            }
        });

        Assert.True(counted == counts, $"Only {counted} of {counts} counts ended within {TestWait.Bound}.");
    }

    private static Task InsertAsync(EngineDatabase database, long id, string title, long[] pages, string[] words) =>
        database.Set("Book").InsertAsync(new LatticeRecord(database.Set("Book").EntityType) { ["Id"] = id, ["Title"] = title, ["Pages"] = pages, ["Words"] = words }).AsTask();
}
