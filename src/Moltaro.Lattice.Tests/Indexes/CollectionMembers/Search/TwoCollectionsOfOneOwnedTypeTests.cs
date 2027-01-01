using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Search;

// A person has two addresses of one owned type, whose lines are one field of that type. An index over the lines of the one
// knows nothing of the lines of the other: what it goes through is the path, not the field at its end.
public sealed class TwoCollectionsOfOneOwnedTypeTests
{
    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {
          "OwnedTypes": [
            { "Id": 1, "Name": "Address", "Fields": [ { "Id": 1, "Name": "Lines", "Type": "List", "Element": { "Type": "String" } } ] }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Person",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Home", "Type": "Owned", "OwnedType": "Address" },
                { "Id": 3, "Name": "Work", "Type": "Owned", "OwnedType": "Address" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByHomeLine", "Fields": [[2, 1, "Element"]] },
                { "Id": 2, "Name": "ByWorkLine", "Fields": [[3, 1, "Element"]] }
              ]
            }
          ]
        }
        """);

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Index_over_the_collection_of_one_owned_value_finds_nothing_by_that_of_another_of_the_same_type()
    {
        await using var database = await TestDatabases.OpenMasterAsync(Schema);
        var persons = database.Set("Person");

        await persons.InsertAsync(Of(database, 1, home: ["Mill Road", "3"], work: ["Harbour"]));
        await persons.InsertAsync(Of(database, 2, home: ["Harbour"], work: ["Mill Road", "Quay"]));

        ExpectFound("ByHomeLine", "Mill Road", [1]);
        ExpectFound("ByWorkLine", "Mill Road", [2]);
        ExpectFound("ByHomeLine", "Harbour", [2]);
        ExpectFound("ByWorkLine", "Harbour", [1]);
        ExpectFound("ByHomeLine", "Quay", []);
        ExpectFound("ByWorkLine", "3", []);

        // The other address keeps its lines.
        var update = persons.CreateUpdate(1L);
        update.ListReplace("Home.Lines", 0, "Quay");
        await update.CommitAsync();

        ExpectFound("ByHomeLine", "Quay", [1]);
        ExpectFound("ByHomeLine", "Mill Road", []);
        ExpectFound("ByHomeLine", "3", [1]);
        ExpectFound("ByWorkLine", "Quay", [2]);
        ExpectFound("ByWorkLine", "Harbour", [1]);
        ExpectFound("ByWorkLine", "Mill Road", [2]);

        void ExpectFound(string index, string line, long[] ids) =>
            Assert.Equal(ids, persons.Index(index).Find(IndexKey.Equal(line)).Select(person => person.Get<long>("Id")).Order());
    }

    private static LatticeRecord Of(ILatticeDatabase database, long id, string[] home, string[] work)
    {
        var address = database.Schema.OwnedTypes.Single();

        return new LatticeRecord(database.Set("Person").EntityType)
        {
            ["Id"] = id,
            ["Home"] = new LatticeOwnedValue(address) { ["Lines"] = home },
            ["Work"] = new LatticeOwnedValue(address) { ["Lines"] = work },
        };
    }
}
