using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.TestSupport.Indexes.EveryType;

// The schema of EveryEntity with the indexes given, in the string encoding given.
internal static class EverySchema
{
    // The enums of the fields Level and Wide, for the schema of whatever holds values of them.
    public const string Enums = """
        {
          "Id": 1, "Name": "Level", "UnderlyingType": "Int16",
          "Members": [ { "Name": "Lowest", "Value": -300 }, { "Name": "Low", "Value": -2 }, { "Name": "High", "Value": 5 }, { "Name": "Highest", "Value": 300 } ]
        },
        {
          "Id": 2, "Name": "Wide", "UnderlyingType": "UInt64",
          "Members": [ { "Name": "One", "Value": 1 }, { "Name": "Above", "Value": 9223372036854775813 }, { "Name": "Last", "Value": 18446744073709551615 } ]
        }
        """;

    // The entity types that the fields Depot and Owner refer to.
    public const string Targets = """
        {
          "Id": 2, "Name": "Depot",
          "Fields": [ { "Id": 1, "Name": "Name", "Type": "String", "Comparison": "OrdinalIgnoreCase" }, { "Id": 2, "Name": "Number", "Type": "Int32" } ],
          "PrimaryKey": [1, 2]
        },
        { "Id": 3, "Name": "Owner", "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" } ], "PrimaryKey": [1] }
        """;

    public static LatticeSchema Compile<TKey>(string keyType, string encoding, IEnumerable<EveryIndex> indexes)
        where TKey : notnull => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{encoding}}",
          "Enums": [ {{Enums}} ],
          "OwnedTypes": [
            {
              "Id": 1, "Name": "Home", "ClrType": "{{typeof(EveryHome).FullName}}",
              "Fields": [ { "Id": 1, "Name": "City", "Type": "String" }, { "Id": 2, "Name": "Zip", "Type": "Int32", "Nullable": true } ]
            }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Every", "ClrType": "{{typeof(EveryEntity<TKey>).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "{{keyType}}" },
                { "Id": 2, "Name": "Boolean", "Type": "Boolean", "Nullable": true },
                { "Id": 3, "Name": "Int8", "Type": "Int8", "Nullable": true },
                { "Id": 4, "Name": "UInt8", "Type": "UInt8", "Nullable": true },
                { "Id": 5, "Name": "Int16", "Type": "Int16", "Nullable": true },
                { "Id": 6, "Name": "UInt16", "Type": "UInt16", "Nullable": true },
                { "Id": 7, "Name": "Int32", "Type": "Int32", "Nullable": true },
                { "Id": 8, "Name": "UInt32", "Type": "UInt32", "Nullable": true },
                { "Id": 9, "Name": "Int64", "Type": "Int64", "Nullable": true },
                { "Id": 10, "Name": "UInt64", "Type": "UInt64", "Nullable": true },
                { "Id": 11, "Name": "Float32", "Type": "Float32", "Nullable": true },
                { "Id": 12, "Name": "Float64", "Type": "Float64", "Nullable": true },
                { "Id": 13, "Name": "Decimal", "Type": "Decimal", "Nullable": true },
                { "Id": 14, "Name": "Guid", "Type": "Guid", "Nullable": true },
                { "Id": 15, "Name": "DateTimeOffset", "Type": "DateTimeOffset", "Nullable": true },
                { "Id": 16, "Name": "DateOnly", "Type": "DateOnly", "Nullable": true },
                { "Id": 17, "Name": "TimeOnly", "Type": "TimeOnly", "Nullable": true },
                { "Id": 18, "Name": "TimeSpan", "Type": "TimeSpan", "Nullable": true },
                { "Id": 19, "Name": "Level", "Type": "Enum", "Enum": "Level", "Nullable": true },
                { "Id": 20, "Name": "Wide", "Type": "Enum", "Enum": "Wide", "Nullable": true },
                { "Id": 21, "Name": "Exact", "Type": "String", "Nullable": true },
                { "Id": 22, "Name": "Folded", "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase" },
                { "Id": 23, "Name": "Region", "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase", "StringStorage": "Dictionary" },
                { "Id": 24, "Name": "Depot", "Type": "Reference", "EntityType": "Depot", "Nullable": true },
                { "Id": 25, "Name": "Owner", "Type": "Reference", "EntityType": "Owner", "Nullable": true },
                { "Id": 26, "Name": "Home", "Type": "Owned", "OwnedType": "Home", "Nullable": true },
                { "Id": 27, "Name": "Count", "Type": "Int32" },
                { "Id": 28, "Name": "Label", "Type": "String" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ {{string.Join(", ", indexes.Select(Declared))}} ]
            },
            {{Targets}}
          ]
        }
        """);

    public static string Declared(EveryIndex index, int place) =>
        $$"""{ "Id": {{place + 1}}, "Name": "{{index.Name}}", "Fields": [ {{string.Join(", ", index.Fields.Select(field => field.Path))}} ]{{(index.Unique ? ", \"Unique\": true" : "")}} }""";
}
