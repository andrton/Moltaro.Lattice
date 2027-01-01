using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// The schema of a Shelf whose members are values of a field of EveryEntity, and its indexes: one over the members of each
// form of a collection, with fields of the shelf before, between and after them, and one over a field of the shelf alone.
internal static class ShelfSchema
{
    private static readonly EveryField Row = EveryField.All.Single(field => field.Name == "Count") with { Name = "Row", Path = "2" };

    private static readonly EveryField Note = EveryField.All.Single(field => field.Name == "Exact") with { Name = "Note", Path = "3" };

    // The values a member can have: those of every field of EveryEntity itself that can be without one.
    public static IReadOnlyList<EveryField> MemberTypes { get; } =
        [.. EveryField.All.Where(field => field.Nullable && !field.Name.StartsWith("Home.", StringComparison.Ordinal))];

    // Every member type with an encoding, and those that hold a text with both: for a test over every type that a run
    // without seeds of its own makes once.
    public static TheoryData<string, string> MemberTypesInEncodings { get; } = InEncodings();

    public static IReadOnlyList<ShelfIndex> IndexesOf(EveryField member)
    {
        return
        [
            Of("ByElement", [Member("""[4, "Element"]""")], shelf => (shelf.Elements ?? []).Select(value => new[] { value })),
            Of("ByMember", [Member("""[5, "Element"]""")], shelf => shelf.Members.Select(value => new[] { value })),
            Of("ByKeyed", [Member("""[6, "Key"]""", nullable: false), Number("""[6, "Value"]""")],
                shelf => shelf.Keyed.Select(entry => new object?[] { entry.Key, entry.Number })),
            Of("ByValue", [Member("""[7, "Value"]""")], shelf => shelf.Values.Select(entry => new[] { entry.Value })),
            Of("ByRowAndLine", [Row, Member("""[8, "Element", 1]"""), Number("""[8, "Element", 2]""", nullable: true)],
                shelf => shelf.Lines.Select(line => new object?[] { shelf.Row, line?.Value, line?.Number })),
            Of("ByLineAndNote", [Member("""[8, "Element", 1]"""), Note], shelf => shelf.Lines.Select(line => new[] { line?.Value, shelf.Note })),
            Of("ByInner", [Number("""[8, "Element", 2]""", nullable: true), Row, Member("""[8, "Element", 3, 1]""")],
                shelf => shelf.Lines.Select(line => new object?[] { line?.Number, shelf.Row, line?.Inner })),
            Of("ByBox", [Member("""[9, 1, "Value", 1]"""), Number("""[9, 1, "Value", 2]""")],
                shelf => (shelf.Box ?? []).Select(entry => new object?[] { entry.Line.Value, entry.Line.Number })),
            Of("ByRow", [Row], shelf => [[shelf.Row]]),
        ];

        EveryField Member(string path, bool nullable = true) => member with { Name = path, Path = path, Nullable = nullable };
    }

    public static LatticeSchema Compile(ShelfAccess access, string encoding, IReadOnlyList<ShelfIndex> indexes)
    {
        var member = Declared(access.Member);

        return LatticeSchema.Compile($$"""
            {
              "StringEncoding": "{{encoding}}",
              "Enums": [ {{EverySchema.Enums}} ],
              "OwnedTypes": [
                {
                  "Id": 1, "Name": "Line", "ClrType": "{{access.Line.FullName}}",
                  "Fields": [
                    { "Id": 1, "Name": "Value", {{member}}, "Nullable": true },
                    { "Id": 2, "Name": "Number", "Type": "Int32" },
                    { "Id": 3, "Name": "Inner", "Type": "Owned", "OwnedType": "Inner", "Nullable": true }
                  ]
                },
                { "Id": 2, "Name": "Inner", "ClrType": "{{access.Inner.FullName}}", "Fields": [ { "Id": 1, "Name": "Value", {{member}}, "Nullable": true } ] },
                {
                  "Id": 3, "Name": "Box", "ClrType": "{{access.Box.FullName}}",
                  "Fields": [ { "Id": 1, "Name": "Lines", "Type": "Map", "Key": { "Type": "Int32" }, "Value": { "Type": "Owned", "OwnedType": "Line" } } ]
                }
              ],
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Shelf", "ClrType": "{{access.Shelf.FullName}}",
                  "Fields": [
                    { "Id": 1, "Name": "Id", "Type": "Int64" },
                    { "Id": 2, "Name": "Row", "Type": "Int32" },
                    { "Id": 3, "Name": "Note", "Type": "String", "Nullable": true },
                    { "Id": 4, "Name": "Elements", "Type": "List", "Element": { {{member}}, "Nullable": true }, "Nullable": true },
                    { "Id": 5, "Name": "Members", "Type": "Set", "Element": { {{member}}, "Nullable": true } },
                    { "Id": 6, "Name": "Keyed", "Type": "Map", "Key": { {{member}} }, "Value": { "Type": "Int32" } },
                    { "Id": 7, "Name": "Values", "Type": "Map", "Key": { "Type": "Int32" }, "Value": { {{member}}, "Nullable": true } },
                    { "Id": 8, "Name": "Lines", "Type": "List", "Element": { "Type": "Owned", "OwnedType": "Line", "Nullable": true } },
                    { "Id": 9, "Name": "Box", "Type": "Owned", "OwnedType": "Box", "Nullable": true }
                  ],
                  "PrimaryKey": [1],
                  "Indexes": [ {{string.Join(", ", indexes.Select((index, place) => EverySchema.Declared(index.Index, place)))}} ]
                },
                {{EverySchema.Targets}}
              ]
            }
            """);
    }

    private static TheoryData<string, string> InEncodings()
    {
        var data = new TheoryData<string, string>();

        foreach (var (place, member) in MemberTypes.Index())
        {
            var holdsText = member.Name is "Exact" or "Folded" or "Region" or "Depot";

            if (holdsText || place % 2 == 0)
            {
                data.Add(member.Name, "Utf8");
            }

            if (holdsText || place % 2 != 0)
            {
                data.Add(member.Name, "Utf16");
            }
        }

        return data;
    }

    private static ShelfIndex Of(string name, IReadOnlyList<EveryField> fields, Func<ShelfRow, IEnumerable<object?[]>> keysOf) =>
        new(new EveryIndex(name, fields, Unique: false), keysOf);

    private static EveryField Number(string path, bool nullable = false) => Row with { Name = path, Path = path, Nullable = nullable };

    // The type of a value as the schema of EveryEntity declares its field.
    private static string Declared(EveryField member) => member.Name switch
    {
        "Level" or "Wide" => $"\"Type\": \"Enum\", \"Enum\": \"{member.Name}\"",
        "Depot" or "Owner" => $"\"Type\": \"Reference\", \"EntityType\": \"{member.Name}\"",
        "Exact" => "\"Type\": \"String\"",
        "Folded" => "\"Type\": \"String\", \"Comparison\": \"OrdinalIgnoreCase\"",
        "Region" => "\"Type\": \"String\", \"Comparison\": \"OrdinalIgnoreCase\", \"StringStorage\": \"Dictionary\"",
        _ => $"\"Type\": \"{member.Name}\"",
    };
}
