using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith;

// A reference to an entity whose key is a text takes that text as its value, and so the beginning of one, by the comparison of
// the key it refers to.
public sealed class BeginningOfAReferenceTests
{
    private static readonly LatticeSchema Parts = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Part",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Maker", "Type": "Reference", "EntityType": "Maker", "Nullable": true },
                { "Id": 3, "Name": "Sellers", "Type": "Set", "Element": { "Type": "Reference", "EntityType": "Maker" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByMaker", "Fields": [2] }, { "Id": 2, "Name": "BySeller", "Fields": [[3, "Element"]] } ]
            },
            {
              "Id": 2, "Name": "Maker",
              "Fields": [ { "Id": 1, "Name": "Code", "Type": "String", "Comparison": "OrdinalIgnoreCase" } ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Reference_to_a_text_key_is_found_by_the_beginning_of_that_key()
    {
        await using var database = await TestDatabases.OpenMasterAsync(Parts);

        await InsertAsync(1, "bolts-de", "north", "south");
        await InsertAsync(2, "BOLTS-PL", "Northeast");
        await InsertAsync(3, "nuts", "south");
        await InsertAsync(4, null);

        ExpectFound("ByMaker", IndexKey.StartsWith("Bolts-"), [1, 2]);
        ExpectFound("ByMaker", IndexKey.StartsWith("bolts-p"), [2]);
        ExpectFound("ByMaker", IndexKey.StartsWith(""), [1, 2, 3]);
        ExpectFound("BySeller", IndexKey.StartsWith("NORTH"), [1, 2]);
        ExpectFound("BySeller", IndexKey.StartsWith("northe"), [2]);

        ValueTask<LatticeWriteResult> InsertAsync(long id, string? maker, params string[] sellers) =>
            database.Set("Part").InsertAsync(new LatticeRecord(database.Set("Part").EntityType) { ["Id"] = id, ["Maker"] = maker, ["Sellers"] = sellers });

        void ExpectFound(string index, IndexKey key, long[] ids)
        {
            Assert.Equal(ids, database.Set("Part").Index(index).Find(key).Select(part => part.Get<long>("Id")).Order());
            Assert.Equal(ids.Length, database.Set("Part").Index(index).Count(key));
        }
    }
}
