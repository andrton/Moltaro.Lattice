using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;

// The database of the tests of a count: an index of one number, a unique one, one of two fields and one over members, and the
// keys by which every item of one number is found in each of them.
internal static class ItemSchema
{
    // The number of the items a test counts, and that of the others.
    public const long Counted = 7;

    public const long Others = 9;

    private static readonly LatticeSchema Schema = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Item", "ClrType": "{{typeof(Item).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Number", "Type": "Int64" },
                { "Id": 3, "Name": "Code", "Type": "String" },
                { "Id": 4, "Name": "Note", "Type": "String", "Nullable": true },
                { "Id": 5, "Name": "Tags", "Type": "List", "Element": { "Type": "Int64" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByNumber", "Fields": [2] },
                { "Id": 2, "Name": "ByCode", "Fields": [3], "Unique": true },
                { "Id": 3, "Name": "ByNumberAndCode", "Fields": [2, 3] },
                { "Id": 4, "Name": "ByNumberAndTag", "Fields": [2, [5, "Element"]] }
              ]
            }
          ]
        }
        """);

    // The ways to find the items of the number Counted. An item can be met again by each of them but the first: by another of its
    // tags, or where a write moves it to.
    public static IReadOnlyList<string> Keys { get; } = ["the full key", "leading fields", "a range", "a set", "every tag", "a range of tags"];

    public static (string Index, IndexKey Key) SearchBy(string key) => key switch
    {
        "the full key" => ("ByNumber", IndexKey.Equal(Counted)),
        "leading fields" => ("ByNumberAndCode", IndexKey.Equal(Counted)),
        "a range" => ("ByNumberAndCode", IndexKey.Equal(Counted).Range(IndexBound.Inclusive("c"), null)),
        "a set" => ("ByNumber", IndexKey.In<long>([Counted + 1, Counted, Counted - 1])),
        "every tag" => ("ByNumberAndTag", IndexKey.Equal(Counted)),
        "a range of tags" => ("ByNumberAndTag", IndexKey.In<long>([Counted]).Range(IndexBound.Exclusive(0), IndexBound.Inclusive(long.MaxValue))),
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "No such key."),
    };

    public static async Task<EngineDatabase> OpenAsync(IEnumerable<Item> items, long? memoryLimit = null, TimeSpan? timeLimit = null, Func<long>? timestamps = null)
    {
        var database = EngineDatabase.Create(
            new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                Schema = Schema,
                ReadMemoryLimit = memoryLimit,
                ReadTimeLimit = timeLimit,
            },
            new EngineTestInputs { ReadTimestamps = timestamps });
        await database.OpenAsync();

        using var batch = database.CreateWriteBatch();

        foreach (var item in items)
        {
            batch.Insert(item);
        }

        await batch.CommitAsync();
        return database;
    }

    public static IEnumerable<Item> Items(int count, int note = 0, long number = Counted, long firstId = 1) =>
        Enumerable.Range(0, count).Select(place => Item.Of(firstId + place, number, note));
}
