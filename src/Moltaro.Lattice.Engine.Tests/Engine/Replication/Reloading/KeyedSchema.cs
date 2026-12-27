using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The database of the reload tests with one more entity type for each kind of primary key (KeyKindEnum), a String key under
// both of its comparisons. Its entities are what a test writes beside the rounds.
internal static partial class KeyedSchema
{
    public static LatticeSchema Schema { get; } = ReloadSchema.With($$"""
        {
          "Id": 3, "Name": "ByInteger", "ClrType": "{{typeof(ByInteger).FullName}}", "PrimaryKey": [1],
          "Fields": [{ "Id": 1, "Name": "Key", "Type": "Int64" }, { "Id": 2, "Name": "Value", "Type": "Int64" }]
        },
        {
          "Id": 4, "Name": "ByGuid", "ClrType": "{{typeof(ByGuid).FullName}}", "PrimaryKey": [1],
          "Fields": [{ "Id": 1, "Name": "Key", "Type": "Guid" }, { "Id": 2, "Name": "Value", "Type": "Int64" }]
        },
        {
          "Id": 5, "Name": "ByText", "ClrType": "{{typeof(ByText).FullName}}", "PrimaryKey": [1],
          "Fields": [{ "Id": 1, "Name": "Key", "Type": "String" }, { "Id": 2, "Name": "Value", "Type": "Int64" }]
        },
        {
          "Id": 6, "Name": "ByTextInAnyCase", "ClrType": "{{typeof(ByTextInAnyCase).FullName}}", "PrimaryKey": [1],
          "Fields": [{ "Id": 1, "Name": "Key", "Type": "String", "Comparison": "OrdinalIgnoreCase" }, { "Id": 2, "Name": "Value", "Type": "Int64" }]
        },
        {
          "Id": 7, "Name": "ByTwo", "ClrType": "{{typeof(ByTwo).FullName}}", "PrimaryKey": [1, 3],
          "Fields": [{ "Id": 1, "Name": "Part", "Type": "Int64" }, { "Id": 2, "Name": "Value", "Type": "Int64" }, { "Id": 3, "Name": "Key", "Type": "String" }]
        }
        """);

    public abstract class Keyed
    {
        public long Value { get; set; }
    }

    public sealed class ByInteger : Keyed
    {
        public long Key { get; set; }
    }

    public sealed class ByGuid : Keyed
    {
        public Guid Key { get; set; }
    }

    public sealed class ByText : Keyed
    {
        public string Key { get; set; } = "";
    }

    public sealed class ByTextInAnyCase : Keyed
    {
        public string Key { get; set; } = "";
    }

    public sealed class ByTwo : Keyed
    {
        public long Part { get; set; }

        public string Key { get; set; } = "";
    }

    [LatticeView(typeof(ByInteger))]
    public readonly ref partial struct ByIntegerView;

    [LatticeView(typeof(ByGuid))]
    public readonly ref partial struct ByGuidView;

    [LatticeView(typeof(ByText))]
    public readonly ref partial struct ByTextView;

    [LatticeView(typeof(ByTextInAnyCase))]
    public readonly ref partial struct ByTextInAnyCaseView;

    [LatticeView(typeof(ByTwo))]
    public readonly ref partial struct ByTwoView;
}
