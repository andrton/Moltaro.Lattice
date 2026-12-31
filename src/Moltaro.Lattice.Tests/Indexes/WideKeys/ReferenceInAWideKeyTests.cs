namespace Moltaro.Lattice.Tests.Indexes.WideKeys;

// A composite reference is one field of a key, however many values its target's key has. So a key of more than five fields
// tells references apart by their last value too, and still gives its own value to the field after a reference, whether the
// reference stands before, at or after the fifth place.
public sealed class ReferenceInAWideKeyTests
{
    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Parcel",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "A", "Type": "Int32" },
                { "Id": 3, "Name": "B", "Type": "Int32" },
                { "Id": 4, "Name": "C", "Type": "Int32" },
                { "Id": 5, "Name": "D", "Type": "Int32" },
                { "Id": 6, "Name": "E", "Type": "Int32" },
                { "Id": 7, "Name": "Depot", "Type": "Reference", "EntityType": "Depot", "Nullable": true },
                { "Id": 8, "Name": "Shelf", "Type": "Int32" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "DepotFourth", "Fields": [2, 3, 4, 7, 5, 6, 8] },
                { "Id": 2, "Name": "DepotFifth", "Fields": [2, 3, 4, 5, 7, 6, 8] },
                { "Id": 3, "Name": "DepotSixth", "Fields": [2, 3, 4, 5, 6, 7, 8] }
              ]
            },
            {
              "Id": 2, "Name": "Depot",
              "Fields": [ { "Id": 1, "Name": "City", "Type": "String" }, { "Id": 2, "Name": "Number", "Type": "Int32" } ],
              "PrimaryKey": [1, 2]
            }
          ]
        }
        """);

    // The first parcel, and one for each way to differ from it: in the number of its depot alone, in the city, in the
    // field E and in the shelf; and two without a depot, which differ in the shelf.
    private static readonly (PrimaryKey? Depot, int E, int Shelf)[] Parcels =
    [
        (PrimaryKey.Create("Kyiv", 1), 5, 1),
        (PrimaryKey.Create("Kyiv", 2), 5, 1),
        (PrimaryKey.Create("Lviv", 1), 5, 1),
        (PrimaryKey.Create("Kyiv", 1), 6, 1),
        (PrimaryKey.Create("Kyiv", 1), 5, 2),
        (null, 5, 1),
        (null, 5, 2),
    ];

    [Theory]
    [InlineData("DepotFourth")]
    [InlineData("DepotFifth")]
    [InlineData("DepotSixth")]
    public async Task Key_of_six_and_of_seven_fields_with_a_reference_finds_the_entities_that_have_all_its_values(string index)
    {
        await using var database = await TestDatabases.OpenMasterAsync(Schema);
        var parcels = database.Set("Parcel");
        List<LatticeRecord> stored = [.. Parcels.Select((parcel, place) => new LatticeRecord(parcels.EntityType)
        {
            ["Id"] = place + 1L, ["A"] = 1, ["B"] = 2, ["C"] = 3, ["D"] = 4, ["E"] = parcel.E, ["Depot"] = parcel.Depot, ["Shelf"] = parcel.Shelf,
        })];

        foreach (var parcel in stored)
        {
            await parcels.InsertAsync(parcel);
        }

        var byIndex = parcels.Index(index);

        foreach (var count in new[] { 6, 7 })
        {
            List<string> fields = [.. byIndex.Definition.Parts.Take(count).Select(part => part.Field.Name)];

            foreach (var parcel in stored)
            {
                var key = fields.Aggregate(IndexKey.All, (leading, field) => leading.ThenEqual(parcel[field]));
                var expected = stored.Where(other => fields.TrueForAll(field => Equals(other[field], parcel[field]))).Select(other => other["Id"]);

                Assert.Equal(expected, byIndex.Find(key).Select(found => found["Id"]).Order());
            }
        }
    }
}
