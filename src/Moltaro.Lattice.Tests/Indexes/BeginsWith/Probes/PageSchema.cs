namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// The schema of BeginningsProbes: a text under each comparison, plain and of a dictionary, alone, after other parts of a key,
// at the fifth and the sixth place of one, and as a member of a List, a Set, a Map and of an owned value.
internal static class PageSchema
{
    public const string EntityType = "Page";

    public static IReadOnlyList<PageIndex> Indexes { get; } =
    [
        new("ByExact", [Exact("3")], page => [[page.Exact]]),
        new("ByFolded", [Folded("4")], page => [[page.Folded]]),
        new("ByRegion", [Folded("5")], page => [[page.Region]]),
        new("ByKindAndExact", [Folded("2"), Exact("3")], page => [[page.Kind, page.Exact]]),
        new("ByKindAndRegion", [Folded("2"), Folded("5")], page => [[page.Kind, page.Region]]),
        new("ByFoldedAndExact", [Folded("4"), Exact("3")], page => [[page.Folded, page.Exact]]),
        new("ByNumbersAndTexts", [.. Numbers(), Folded("2"), Exact("3")], page => [KeyOf(page, page.Kind, page.Exact)]),
        new("ByWord", [Folded("""[10, "Element"]""")], page => page.Words.Select(word => new object?[] { word })),
        new("ByCode", [Exact("""[11, "Element"]""")], page => page.Codes.Select(code => new object?[] { code })),
        new("ByKindAndWord", [Folded("2"), Folded("""[10, "Element"]""")], page => page.Words.Select(word => new object?[] { page.Kind, word })),
        new("ByLine", [Folded("""[12, "Element", 1]"""), Exact("""[12, "Element", 2]"""), Number("""[12, "Element", 3]""")],
            page => page.Lines.Select(line => new object?[] { line?.Kind, line?.Text, line?.Number })),
        new("ByName", [Folded("""[13, "Key"]"""), Exact("""[13, "Value"]""")], page => page.Names.Select(name => new object?[] { name.Key, name.Value })),
        new("ByNumbersAndLine", [.. Numbers(), Folded("""[12, "Element", 1]"""), Exact("""[12, "Element", 2]""")],
            page => page.Lines.Select(line => KeyOf(page, line?.Kind, line?.Text))),
    ];

    public static LatticeSchema Compile(string encoding) => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{encoding}}",
          "OwnedTypes": [
            {
              "Id": 1, "Name": "Line",
              "Fields": [
                { "Id": 1, "Name": "Kind", "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase" },
                { "Id": 2, "Name": "Text", "Type": "String", "Nullable": true },
                { "Id": 3, "Name": "Number", "Type": "Int32" }
              ]
            }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "{{EntityType}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Kind", "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase" },
                { "Id": 3, "Name": "Exact", "Type": "String", "Nullable": true },
                { "Id": 4, "Name": "Folded", "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase" },
                { "Id": 5, "Name": "Region", "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase", "StringStorage": "Dictionary" },
                { "Id": 6, "Name": "A", "Type": "Int32" },
                { "Id": 7, "Name": "B", "Type": "Int32" },
                { "Id": 8, "Name": "C", "Type": "Int32" },
                { "Id": 9, "Name": "D", "Type": "Int32" },
                { "Id": 10, "Name": "Words", "Type": "List", "Element": { "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase" } },
                { "Id": 11, "Name": "Codes", "Type": "Set", "Element": { "Type": "String" } },
                { "Id": 12, "Name": "Lines", "Type": "List", "Element": { "Type": "Owned", "OwnedType": "Line", "Nullable": true } },
                { "Id": 13, "Name": "Names", "Type": "Map", "Key": { "Type": "String", "Comparison": "OrdinalIgnoreCase" }, "Value": { "Type": "String", "Nullable": true } }
              ],
              "PrimaryKey": [1],
              "Indexes": [ {{string.Join(", ", Indexes.Select((index, place) => index.Declared(place + 1)))}} ]
            }
          ]
        }
        """);

    private static PagePart Exact(string path) => new(path, IsText: true, IgnoresCase: false);

    private static PagePart Folded(string path) => new(path, IsText: true, IgnoresCase: true);

    private static PagePart Number(string path) => new(path, IsText: false, IgnoresCase: false);

    private static PagePart[] Numbers() => [Number("6"), Number("7"), Number("8"), Number("9")];

    private static object?[] KeyOf(Page page, Spelling? kind, Spelling? text) => [page.Numbers[0], page.Numbers[1], page.Numbers[2], page.Numbers[3], kind, text];
}
