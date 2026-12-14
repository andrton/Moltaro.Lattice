using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Build;

// The schema of the tests of the build of the secondary indexes when a node loads, in a UTF-8 database: the
// entity types of IndexSchema, whose indexes have a fixed part (Counted.ByNumber, Ranked.ByNumber), a text
// copied or shared (Ranked.ByLogin), a Dictionary text compared without case (Ranked.ByRegion) and three text
// parts (Tripled.ByAll), and two of its own:
// - Pair: the key Id, Number, a nullable Int64, and Name, a nullable String, in the index ByNumberAndName;
// - Badge: the key Id and Code, a String, in the unique index ByCode.
// The values of an entity are drawn from its id and a state, so that the keys of a load do not follow the order
// of the ids, many of them are equal, and a write of another state moves them. Every distinct text compared
// without case has one spelling, so that two nodes that hold the same entities hold the same keys in one order.
internal static class BuildSchema
{
    // The reason of the tests that only a build of the indexes in bulk can pass.
    public const string NotBuiltInBulk = "The secondary indexes are not built in bulk when a node loads yet.";

    // The entity types of the schema that have an index, in the order of the schema.
    public static readonly string[] IndexedTypes = ["Pair", "Badge", "Counted", "Ranked", "Tripled"];

    // The records a write batch of the tests holds at most.
    private const int BatchRecords = 500;

    public static LatticeSchema Schema { get; } = IndexSchema.With("Utf8", """
        {
          "Id": 50, "Name": "Pair",
          "Fields": [
            { "Id": 1, "Name": "Id", "Type": "Int64" },
            { "Id": 2, "Name": "Number", "Type": "Int64", "Nullable": true },
            { "Id": 3, "Name": "Name", "Type": "String", "Nullable": true }
          ],
          "PrimaryKey": [1],
          "Indexes": [ { "Id": 1, "Name": "ByNumberAndName", "Fields": [2, 3] } ]
        },
        {
          "Id": 51, "Name": "Badge",
          "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Code", "Type": "String" } ],
          "PrimaryKey": [1],
          "Indexes": [ { "Id": 1, "Name": "ByCode", "Fields": [2], "Unique": true } ]
        },
        """);

    // Inserts an entity of every indexed entity type for each id from first on, count of them, in their first
    // state, in write batches.
    public static Task InsertAsync(ILatticeDatabase database, long first, int count) =>
        WriteAsync(database, Enumerable.Range(0, count).Select(offset => first + offset), static (batch, set, id) => batch.Insert(RecordOf(set, id, state: 0)));

    // The writes after a load of count entities of every indexed entity type: a delete of every fifth, a
    // replace that moves every key of the one after it, and inserts of a fifth as many more.
    public static async Task ChangeAsync(ILatticeDatabase database, int count)
    {
        var ids = Enumerable.Range(1, count).Select(id => (long)id).ToList();

        await WriteAsync(database, ids.Where(id => id % 5 == 0), static (batch, set, id) => batch.Delete(set.EntityType.Name, id));
        await WriteAsync(database, ids.Where(id => id % 5 == 1), static (batch, set, id) => batch.Replace(RecordOf(set, id, state: 1)));
        await InsertAsync(database, count + 1, count / 5);
    }

    // The entity of the type of the set with the id, in the state given.
    public static LatticeRecord RecordOf(ILatticeSet set, long id, int state)
    {
        var drawn = Draw(id, state);
        var record = new LatticeRecord(set.EntityType) { ["Id"] = id };

        switch (set.EntityType.Name)
        {
            case "Pair":
                record["Number"] = id % 7 == 0 ? null : (long)(drawn % 50);
                record["Name"] = id % 5 == 0 ? null : $"name {drawn % 30:D2}";
                break;

            case "Badge":
                record["Code"] = id % 4 == 0 ? $"{new string('c', 70)}{drawn:X16}-{id}" : $"code {drawn:X16}-{id}";
                break;

            case "Counted":
                record["Number"] = (long)(drawn % 500);
                break;

            case "Ranked":
                record["Number"] = (long)(drawn % 1_000);
                record["Login"] = id % 3 == 0 ? $"{new string('h', 80)}{drawn:D20}-{id}" : $"login {drawn % 100_000:D5}-{id}";
                record["Region"] = (drawn % 4) switch
                {
                    0 => "alpha",
                    1 => "Beta",
                    2 => "GAMMA",
                    _ => $"region {drawn % 3} ".PadRight(90, 'r'),
                };
                break;

            case "Tripled":
                record["First"] = $"first {drawn % 7}";
                record["Second"] = $"second {drawn % 13:D2}";
                record["Third"] = id % 5 == 0 ? $"{new string('t', 70)}{drawn % 1_000:D3}" : $"third {drawn % 1_000:D3}";
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(set), set.EntityType.Name, "The entity type has no index of these tests.");
        }

        return record;
    }

    // The text of a key for the comparisons of the tests: the values of its parts, a null told apart.
    public static string TextOf(IEnumerable<object?> values) =>
        string.Join("\u0001", values.Select(value => value is null ? "\u0000" : Convert.ToString(value, CultureInfo.InvariantCulture)));

    // One write for each id and each indexed entity type, in write batches.
    private static async Task WriteAsync(ILatticeDatabase database, IEnumerable<long> ids, Action<ILatticeWriteBatch, ILatticeSet, long> write)
    {
        foreach (var chunk in ids.Chunk(BatchRecords / IndexedTypes.Length))
        {
            using var batch = database.CreateWriteBatch();

            foreach (var entityType in IndexedTypes)
            {
                var set = database.Set(entityType);

                foreach (var id in chunk)
                {
                    write(batch, set, id);
                }
            }

            await batch.CommitAsync();
        }
    }

    // A value drawn from the id and the state, the same on every run.
    private static ulong Draw(long id, int state)
    {
        var mixed = ((ulong)id * 0x9E3779B97F4A7C15UL) ^ ((ulong)(state + 1) * 0xBF58476D1CE4E5B9UL);

        mixed ^= mixed >> 31;
        mixed *= 0x94D049BB133111EBUL;

        return mixed ^ (mixed >> 29);
    }
}
