using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Versions;

// Two entity types that differ only in their version, an Int64 of Numbered and a String of Stamped, used by name.
internal static class VersionedTypes
{
    public const string Numbered = "Numbered";
    public const string Stamped = "Stamped";

    public static LatticeSchema Schema { get; } = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Numbered", "Version": "Version",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Version", "Type": "Int64" }
              ],
              "PrimaryKey": [1]
            },
            {
              "Id": 2, "Name": "Stamped", "Version": "Version",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Version", "Type": "String", "Nullable": true }
              ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

    public static LatticeRecord Of(ILatticeDatabase node, string entityType, long id, string name) =>
        new(node.Set(entityType).EntityType) { ["Id"] = id, ["Name"] = name };

    // What an application keeps of the state of an entity to write on it later.
    public static KeptState Read(ILatticeDatabase node, string entityType, long id)
    {
        Assert.True(node.Set(entityType).TryGet(id, out var record, out var revision), $"The node holds no {entityType} {id}.");

        return new KeptState(id, record["Version"], revision);
    }
}
