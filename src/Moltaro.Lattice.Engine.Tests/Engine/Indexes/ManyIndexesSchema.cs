using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// A schema of one entity type of the name given: the key Id and as many Int64 fields as it has indexes,
// Value0 on, each in a secondary index of its own, ByValue0 on. The field ValueN has the identity N + 2 and
// its index ByValueN the identity N + 1.
internal static class ManyIndexesSchema
{
    public static LatticeSchema Of(string entityType, int indexes) => LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "{{entityType}}",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }{{Fields(indexes)}} ],
              "PrimaryKey": [1],
              "Indexes": [ {{Declarations(indexes)}} ]
            }
          ]
        }
        """);

    // A record of the entity type with the key and a value for each field, ValueN taking the N-th.
    public static LatticeRecord RecordOf(ILatticeSet set, long id, IReadOnlyList<long> values)
    {
        var record = new LatticeRecord(set.EntityType) { ["Id"] = id };

        for (var field = 0; field < values.Count; field++)
        {
            record[$"Value{field}"] = values[field];
        }

        return record;
    }

    private static string Fields(int indexes) =>
        string.Concat(Enumerable.Range(0, indexes).Select(field => $$""", { "Id": {{field + 2}}, "Name": "Value{{field}}", "Type": "Int64" }"""));

    private static string Declarations(int indexes) =>
        string.Join(", ", Enumerable.Range(0, indexes).Select(field => $$"""{ "Id": {{field + 1}}, "Name": "ByValue{{field}}", "Fields": [{{field + 2}}] }"""));
}
