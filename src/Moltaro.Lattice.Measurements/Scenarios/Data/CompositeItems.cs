using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// The database of the searches of indexes of several fields, MemoryOnly, through two classes: NumberItem, of fixed fields,
// and TextItem, of Plain texts of 8 bytes compared Ordinal. Ten items in a row share Group and Part and differ in Number.
// In the first half every ten has a Group of its own; in the second a hundred tens share one, so that a search there
// compares several fields of most of the entries it meets.
internal sealed class CompositeItems : IDisposable
{
    // The items of each class.
    public const int Count = 100_000;

    public const int Half = Count / 2;

    // The items in a row that share Group and Part.
    public const int Ten = 10;

    // The index of either class over Group, Part and Number.
    public const string ThreeFields = "ByThree";

    // The index of NumberItem over Group, Branch, Section, Part and Number.
    public const string FiveFields = "ByFive";

    private const int TensOfAGroup = 100;

    private const int TextBytes = 8;

    private readonly ILatticeDatabase _database;

    private CompositeItems(ILatticeDatabase database, NumberItem[] numbers, TextItem[] texts, string loaded)
    {
        _database = database;
        Numbers = numbers;
        Texts = texts;
        Loaded = loaded;
        NumberSet = database.Set<NumberItem>();
        TextSet = database.Set<TextItem>();
    }

    // The items as they were inserted, each at its place.
    public NumberItem[] Numbers { get; }

    public TextItem[] Texts { get; }

    public ILatticeSet<NumberItem> NumberSet { get; }

    public ILatticeSet<TextItem> TextSet { get; }

    // The line of a report that says what was loaded, and how long it took.
    public string Loaded { get; }

    // Opens the database and inserts the items through their classes, one after the other on this thread.
    public static CompositeItems Load()
    {
        var database = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema(),
        });

        database.OpenAsync().AsTask().GetAwaiter().GetResult();

        NumberItem[] numbers = [.. Enumerable.Range(0, Count).Select(NumbersAt)];
        TextItem[] texts = [.. Enumerable.Range(0, Count).Select(TextsAt)];
        var inserting = Stopwatch.StartNew();

        Insert(database.Set<NumberItem>(), numbers);
        Insert(database.Set<TextItem>(), texts);

        var loaded = $"Database: the engine, MemoryOnly; {ReadSeries.Number(Count)} items of fixed fields and {ReadSeries.Number(Count)} of texts inserted through their classes in {ReadSeries.Seconds(inserting.Elapsed)} s";

        return new CompositeItems(database, numbers, texts, loaded);
    }

    public void Dispose() => _database.Dispose();

    private static void Insert<TEntity>(ILatticeSet<TEntity> set, TEntity[] items)
        where TEntity : class
    {
        foreach (var item in items)
        {
            set.InsertAsync(item).AsTask().GetAwaiter().GetResult();
        }
    }

    private static int GroupAt(int place) => place < Half ? place / Ten : (Half / Ten) + (place / (Ten * TensOfAGroup));

    private static int PartAt(int place) => place / Ten % TensOfAGroup;

    private static NumberItem NumbersAt(int place) => new()
    {
        Id = place + 1,
        Group = GroupAt(place),
        Branch = GroupAt(place),
        Section = GroupAt(place),
        Part = PartAt(place),
        Number = place % Ten,
    };

    private static TextItem TextsAt(int place) => new()
    {
        Id = place + 1,
        Group = TextItems.Distinct(GroupAt(place), TextBytes),
        Part = TextItems.Distinct(PartAt(place), TextBytes),
        Number = TextItems.Distinct(place % Ten, TextBytes),
    };

    private static LatticeSchema Schema() => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "Utf8",
          "EntityTypes": [
            {
              "Id": 1, "Name": "NumberItem", "ClrType": "{{typeof(NumberItem).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Group", "Type": "Int32" },
                { "Id": 3, "Name": "Branch", "Type": "Int64" },
                { "Id": 4, "Name": "Section", "Type": "Int64" },
                { "Id": 5, "Name": "Part", "Type": "Int64" },
                { "Id": 6, "Name": "Number", "Type": "Int64" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "{{ThreeFields}}", "Fields": [2, 5, 6] },
                { "Id": 2, "Name": "{{FiveFields}}", "Fields": [2, 3, 4, 5, 6] }
              ]
            },
            {
              "Id": 2, "Name": "TextItem", "ClrType": "{{typeof(TextItem).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Group", "Type": "String", "StringStorage": "Plain", "Comparison": "Ordinal" },
                { "Id": 3, "Name": "Part", "Type": "String", "StringStorage": "Plain", "Comparison": "Ordinal" },
                { "Id": 4, "Name": "Number", "Type": "String", "StringStorage": "Plain", "Comparison": "Ordinal" }
              ],
              "PrimaryKey": [1],
              "Indexes": [{ "Id": 1, "Name": "{{ThreeFields}}", "Fields": [2, 3, 4] }]
            }
          ]
        }
        """);

    // Branch and Section repeat Group, so that the keys of a group under FiveFields first differ in their fourth field.
    public sealed class NumberItem
    {
        public long Id { get; set; }

        public int Group { get; set; }

        public long Branch { get; set; }

        public long Section { get; set; }

        public long Part { get; set; }

        public long Number { get; set; }
    }

    public sealed class TextItem
    {
        public long Id { get; set; }

        public string Group { get; set; } = "";

        public string Part { get; set; } = "";

        public string Number { get; set; } = "";
    }
}
