using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith;

// A search of a field by the beginning of its text, and a condition by one, give what the model of an index gives over the
// texts that stand beside each beginning (BeginningTexts): by every form of Find, in both directions, in pages and by Count.
public sealed class FieldsAroundABeginningTests
{
    private const int Given = 0;

    private const int Other = 1;

    // A text of a dictionary is read as any other once it is found, and the text of an encoding in every place alike.
    public static TheoryData<string, string, string> Places =>
    [
        .. new MatrixTheoryData<string, string, string>(["Exact", "Folded"], ["Utf8"], ["alone", "after a value", "after two values", "after a set", "before another field"]),
        ("Exact", "Utf16", "alone"),
        ("Folded", "Utf16", "alone"),
        ("Region", "Utf8", "alone"),

        // A step writes the texts of the first five places of a key as bytes, and compares one after them as it was given.
        ("Exact", "Utf8", "after five values"),
        ("Folded", "Utf8", "after five values"),
    ];

    public static TheoryData<string, string> Fields => new MatrixTheoryData<string, string>(["Exact", "Folded"], ["Utf8", "Utf16"]);

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Search_by_the_beginning_of_a_text_finds_what_the_model_does(string name, string encoding, string place)
    {
        var text = BeginningTexts.Of(FieldOf(name));
        var (count, number) = (FieldOf("Count"), FieldOf("Int32"));
        EveryField[] fields = place switch
        {
            "alone" => [text],
            "after two values" => [number, count, text],
            "after five values" => [FieldOf("Int8"), FieldOf("Int16"), FieldOf("Int64"), number, count, text],
            "before another field" => [text, count],
            _ => [count, text],
        };
        var index = new EveryIndex("ByText", fields, Unique: false);
        var (rows, random) = (RowsOf(text), new Random(1));
        await using var database = await OpenAsync(encoding, rows, index);

        foreach (var beginning in BeginningTexts.Beginnings)
        {
            EveryAnswer.Expect<long>(database, $"{name}, {encoding}", rows, place switch
            {
                "after a value" => new EverySearch(index, [Given], null, [], null, null, beginning),
                "after two values" => new EverySearch(index, [null, Given], null, [], null, null, beginning),
                "after five values" => new EverySearch(index, [null, null, null, null, Given], null, [], null, null, beginning),
                "after a set" => new EverySearch(index, [], [Other, 7, Given], [], null, null, beginning),
                _ => new EverySearch(index, [], null, [], null, null, beginning),
            }, random);
        }
    }

    // The entities come by another index, and the beginning is asked of each.
    [Theory]
    [MemberData(nameof(Fields))]
    public async Task Condition_by_the_beginning_of_a_text_leaves_what_the_model_does(string name, string encoding)
    {
        var text = BeginningTexts.Of(FieldOf(name));
        var byCount = new EveryIndex("ByCount", [FieldOf("Count")], Unique: false);
        var byText = new EveryIndex("ByText", [text], Unique: false);
        var byBoth = new EveryIndex("ByBoth", [FieldOf("Count"), text], Unique: false);
        var (rows, random) = (RowsOf(text), new Random(2));
        await using var database = await OpenAsync(encoding, rows, byCount, byText, byBoth);

        foreach (var beginning in BeginningTexts.Beginnings)
        {
            EveryAnswer.Expect<long>(database, $"{name}, {encoding}", rows, EverySearchMaker.Whole(byCount), random,
                new EverySearch(byText, [], null, [], null, null, beginning));
            EveryAnswer.Expect<long>(database, $"{name}, {encoding}", rows, EverySearchMaker.Whole(byCount), random,
                new EverySearch(byBoth, [], [Given, 7], [], null, null, beginning));
        }
    }

    private static EveryField FieldOf(string name) => EveryField.All.Single(field => field.Name == name);

    // Every text, a null beside them, and some of them beside another value of Count and of Int32.
    private static List<EveryRow> RowsOf(EveryField text)
    {
        List<(string? Text, int Count, object? Number)> rows =
        [
            (null, Given, null), (null, Other, null), (null, Given, 1),
            .. BeginningTexts.Texts.Concat(BeginningTexts.LargeTexts).Select(held => (held, Given, (object?)null)),
            .. BeginningTexts.Texts.Take(30).SelectMany(held => new[] { (held, Other, (object?)null), (held, Given, 1) }),
        ];

        return [.. rows.Select((row, place) =>
        {
            var values = EveryField.All.ToDictionary(field => field.Name, field => field.Nullable ? null : (object?)"");
            values["Count"] = row.Count;
            values["Int32"] = row.Number;
            values[text.Name] = row.Text;
            return EveryRow.Of((long)place, values);
        })];
    }

    private static async Task<ILatticeDatabase> OpenAsync(string encoding, List<EveryRow> rows, params EveryIndex[] indexes)
    {
        var database = await TestDatabases.OpenMasterAsync(EverySchema.Compile<long>("Int64", encoding, indexes));
        var batch = database.CreateWriteBatch();

        foreach (var row in rows)
        {
            batch.Insert(row.ToEntity<long>());
        }

        await batch.CommitAsync();
        return database;
    }
}
