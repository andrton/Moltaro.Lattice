using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// An item of the reads by the key of a unique index: the same value is its primary key and its Unique, so that a read by
// either takes the same key and finds the same entity.
internal sealed class UniqueItem<TKey>
    where TKey : notnull
{
    // The unique index over Unique.
    public const string Index = "ByUnique";

    public TKey Id { get; set; } = default!;

    public TKey Unique { get; set; } = default!;

    // The schema with the type of field that stores a TKey; a String is Plain and compared Ordinal.
    public static LatticeSchema Schema(LatticeFieldTypeEnum type) => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "Utf8",
          "EntityTypes": [
            {
              "Id": 1, "Name": "UniqueItem", "ClrType": "{{typeof(UniqueItem<TKey>).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "{{type}}" },
                { "Id": 2, "Name": "Unique", "Type": "{{type}}" }
              ],
              "PrimaryKey": [1],
              "Indexes": [{ "Id": 1, "Name": "{{Index}}", "Fields": [2], "Unique": true }]
            }
          ]
        }
        """);
}
