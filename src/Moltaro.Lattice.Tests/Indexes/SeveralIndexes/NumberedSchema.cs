namespace Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

// The indexes of Numbered: one over each of its two numbers, which are never null, so that the engine compares an entry as
// one number, and a unique one over its code, which many can have none of.
internal static class NumberedSchema
{
    private static readonly LatticeSchema Schema = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Numbered", "ClrType": "{{typeof(Numbered).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "First", "Type": "Int64" },
                { "Id": 3, "Name": "Second", "Type": "Int64" },
                { "Id": 4, "Name": "Code", "Type": "String", "Nullable": true }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByFirst", "Fields": [2] },
                { "Id": 2, "Name": "BySecond", "Fields": [3] },
                { "Id": 3, "Name": "ByCode", "Fields": [4], "Unique": true }
              ]
            }
          ]
        }
        """);

    public static async Task<ILatticeDatabase> OpenAsync(IEnumerable<Numbered> rows)
    {
        var database = await TestDatabases.OpenMasterAsync(Schema);

        foreach (var row in rows)
        {
            await database.Set<Numbered>().InsertAsync(row);
        }

        return database;
    }
}
