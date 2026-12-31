using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// The indexes of Mover: its group alone and with the fields after it, a unique slot alone and after a tag, and six fields of
// which the first three are the same in every entity (Constants).
internal static class MoverSchema
{
    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Mover", "ClrType": "{{typeof(Mover).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Kind", "Type": "Int32" },
                { "Id": 3, "Name": "Zone", "Type": "String" },
                { "Id": 4, "Name": "Flag", "Type": "Boolean" },
                { "Id": 5, "Name": "Group", "Type": "Int32", "Nullable": true },
                { "Id": 6, "Name": "Tag", "Type": "String", "Nullable": true, "Comparison": "OrdinalIgnoreCase" },
                { "Id": 7, "Name": "Number", "Type": "Int64", "Nullable": true },
                { "Id": 8, "Name": "Slot", "Type": "Int32", "Nullable": true },
                { "Id": 9, "Name": "Version", "Type": "Int64" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByGroup", "Fields": [5] },
                { "Id": 2, "Name": "ByGroupTag", "Fields": [5, 6] },
                { "Id": 3, "Name": "ByGroupTagNumber", "Fields": [5, 6, 7] },
                { "Id": 4, "Name": "BySlot", "Fields": [8], "Unique": true },
                { "Id": 5, "Name": "ByTagSlot", "Fields": [6, 8], "Unique": true },
                { "Id": 6, "Name": "ByWide", "Fields": [2, 3, 4, 5, 6, 7] }
              ]
            }
          ]
        }
        """);

    // The values of the first three fields of ByWide.
    public static IndexKey Constants => IndexKey.Equal(7, "z", true);
}
