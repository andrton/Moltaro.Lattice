using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Writes;

// Two people edit the same profile in a form: each reads it, changes a field and saves the whole
// object. The version on the entity type keeps the second save from undoing the first: every read
// fills it, a replace succeeds only from the current version, and a successful replace writes the new
// version back into the object it saved. A save that fails is made again from a copy read anew.
internal static class VersionSample
{
    private static readonly string SchemaJson = $$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Profile", "ClrType": "{{typeof(Profile).FullName}}", "Version": "ConcurrencyStamp",
              "Fields": [
                { "Id": 1, "Name": "Login", "Type": "String" },
                { "Id": 2, "Name": "DisplayName", "Type": "String" },
                { "Id": 3, "Name": "ConcurrencyStamp", "Type": "String", "Nullable": true }
              ],
              "PrimaryKey": [1]
            }
          ]
        }
        """;

    public static async Task RunAsync()
    {
        Console.WriteLine("== Versions ==");

        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "profiles",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = LatticeSchema.Compile(SchemaJson),
        });
        var profiles = database.Set<Profile>();
        await profiles.InsertAsync(new Profile { Login = "ada", DisplayName = "Ada" });

        // Both people open the form: each holds its own copy, with the version it read.
        var first = profiles.Get("ada")!;
        var second = profiles.Get("ada")!;
        Console.WriteLine($"Both copies hold the same version: {first.ConcurrencyStamp == second.ConcurrencyStamp}.");

        // The first saves. The replace succeeds and writes the new version back into its copy.
        first.DisplayName = "Ada Lovelace";
        await profiles.ReplaceAsync(first);
        Console.WriteLine($"The first save succeeded. Its copy holds the current version: {first.ConcurrencyStamp == profiles.Get("ada")!.ConcurrencyStamp}.");

        // The second saves from a copy that is no longer current: the replace fails and changes nothing.
        second.DisplayName = "Countess of Lovelace";
        try
        {
            await profiles.ReplaceAsync(second);
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.RevisionConflict)
        {
            Console.WriteLine($"The second save failed with {exception.Error}: the profile changed since it was read.");

            // The second person reads the profile again, sees the first change, makes theirs on the
            // current copy and saves it; this replace succeeds.
            var current = profiles.Get("ada")!;
            Console.WriteLine($"The current display name is {current.DisplayName}.");
            current.DisplayName = "Ada Lovelace, Countess of Lovelace";
            await profiles.ReplaceAsync(current);
            Console.WriteLine("The second save from the current copy succeeded.");
        }

        Console.WriteLine($"Display name: {profiles.Get("ada")!.DisplayName}.");
        Console.WriteLine();
    }
}
