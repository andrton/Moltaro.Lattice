using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// A Durable master of the tests of progress and the entities it stores, each a value or a key of the size a test gives.
internal static class Blobs
{
    public static readonly TimeSpan DefaultAttempt = new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName }.PersistenceAttemptTimeout;

    public static LatticeDatabaseOptions Options(ILatticePersistenceProvider provider, TimeSpan? attempt = null, long? memory = null, TimeSpan? open = null,
        TimeSpan? recovery = null) => new()
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = Schema(),
            PersistenceAttemptTimeout = attempt ?? Transfer.AttemptTimeout,
            LeadershipCheckInterval = TimeSpan.FromDays(1),
            OpenTimeout = open ?? new LatticeDatabaseOptions().OpenTimeout,
            PersistenceRecoveryTimeout = recovery ?? new LatticeDatabaseOptions().PersistenceRecoveryTimeout,

            // No checkpoint starts before the close or the test.
            CheckpointAge = TimeSpan.FromDays(1),
            MemoryLimit = memory,
        };

    // An entity whose value takes the bytes given, which no layer can compress.
    public static LatticeRecord Blob(ILatticeSet blobs, long id, int bytes)
    {
        var data = new byte[bytes];
        new Random((int)id).NextBytes(data);
        return new(blobs.EntityType) { ["Id"] = id, ["Data"] = data };
    }

    // An entity whose key has the characters given, two bytes each in a save, and which has nothing else.
    public static LatticeRecord Named(ILatticeSet names, long id, int characters) =>
        new(names.EntityType) { ["Name"] = id.ToString(CultureInfo.InvariantCulture).PadRight(characters, 'n') };

    private static LatticeSchema Schema() => LatticeSchema.Compile("""
        {
          "SchemaVersion": 1,
          "EntityTypes": [
            {
              "Id": 1, "Name": "Blob",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Data", "Type": "Binary" }
              ],
              "PrimaryKey": [1]
            },
            {
              "Id": 2, "Name": "Named",
              "Fields": [ { "Id": 1, "Name": "Name", "Type": "String" } ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);
}
