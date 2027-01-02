using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// The cost of a condition by the beginning of a text over the members of a collection (docs/decisions/index-access.md, "Cost of a
// search"): its ends are written once for an entity.
public sealed class ConditionByABeginningTests
{
    private static readonly LatticeSchema Books = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Book",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Title", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                { "Id": 3, "Name": "Words", "Type": "List", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByTitle", "Fields": [2] },
                { "Id": 2, "Name": "ByWord", "Fields": [[3, "Element"]] }
              ]
            }
          ]
        }
        """);

    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Ends_of_a_beginning_are_written_once_for_an_entity_however_many_members_it_has()
    {
        const int Entities = 3;
        await using var database = await EngineMaster.OpenAsync(Books);
        var books = database.Set("Book");
        string[] words = [.. Enumerable.Range(0, 200).Select(word => $"SC{word}")];

        for (var id = 1L; id <= Entities; id++)
        {
            await books.InsertAsync(new LatticeRecord(books.EntityType) { ["Id"] = id, ["Title"] = "title", ["Words"] = words });
        }

        var written = 0;

        foreach (var index in database.Parts!.Tables.Stored(1).MemberIndexes)
        {
            index.EndsWritten = () => written++;
        }

        Assert.Empty(books.Index("ByTitle").Find(IndexKey.Equal("title"), books.Index("ByWord").Condition(IndexKey.StartsWith("ſcr"))));
        Assert.Equal(Entities, written);
    }
}
