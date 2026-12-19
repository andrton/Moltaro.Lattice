namespace Moltaro.Lattice.Tests.Versions;

// The schema of the version tests: Ledger has an Int64 version, Profile a String version, and
// each an index on Name. Ledger is used through its class and by name, Profile the same.
internal static class VersionSchema
{
    public static readonly LatticeSchema Schema = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Ledger", "ClrType": "{{typeof(Ledger).FullName}}", "Version": "Version",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Version", "Type": "Int64" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2] } ]
            },
            {
              "Id": 2, "Name": "Profile", "ClrType": "{{typeof(Profile).FullName}}", "Version": "ConcurrencyStamp",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "String" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "ConcurrencyStamp", "Type": "String", "Nullable": true }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2] } ]
            }
          ]
        }
        """);

    public static ValueTask<ILatticeDatabase> OpenMasterAsync() => TestDatabases.OpenMasterAsync(Schema);

    public static LatticeRecord LedgerRecord(ILatticeSet ledgers, long id, string name) =>
        new(ledgers.EntityType) { ["Id"] = id, ["Name"] = name };

    public static LatticeRecord ProfileRecord(ILatticeSet profiles, string id, string name) =>
        new(profiles.EntityType) { ["Id"] = id, ["Name"] = name };

    // Replaces the profile with its current state until its stamp holds a lower-case letter, so that the
    // upper-case spelling of the stamp differs from it; returns that stamp.
    public static async Task<string> StampWithALetterAsync(ILatticeSet<Profile> profiles, string id)
    {
        var stamp = profiles.Get(id)!.ConcurrencyStamp!;

        while (!stamp.Any(char.IsAsciiLetterLower))
        {
            await profiles.ReplaceAsync(profiles.Get(id)!);
            stamp = profiles.Get(id)!.ConcurrencyStamp!;
        }

        return stamp;
    }

    // Awaits every write, which the caller started together, and asserts that exactly one
    // succeeded and every other failed with RevisionConflict.
    public static async Task ExpectExactlyOneSuccessAsync(params ValueTask<LatticeWriteResult>[] writes)
    {
        var successes = 0;
        foreach (var write in writes)
        {
            try
            {
                await write;
                successes++;
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.RevisionConflict)
            {
            }
        }

        Assert.Equal(1, successes);
    }
}
