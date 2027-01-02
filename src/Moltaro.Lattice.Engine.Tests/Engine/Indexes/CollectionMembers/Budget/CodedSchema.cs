using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget;

// What the tests of the memory of an index over members store: Coded, with a List of numbers in the index ByCode, a List of
// texts in ByWord and a List of numbers in no index; and the fillers of FullArena.
internal static class CodedSchema
{
    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "StringEncoding": "Utf8",
          "EntityTypes": [
            {
              "Id": 1, "Name": "Coded",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Codes", "Type": "List", "Element": { "Type": "Int64" } },
                { "Id": 3, "Name": "Words", "Type": "List", "Element": { "Type": "String" } },
                { "Id": 4, "Name": "Others", "Type": "List", "Element": { "Type": "Int64" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByCode", "Fields": [[2, "Element"]] }, { "Id": 2, "Name": "ByWord", "Fields": [[3, "Element"]] } ]
            },
            {{FullArena.FillerType}}
          ]
        }
        """);

    public static LatticeRecord RecordOf(ILatticeDatabase database, long id, IEnumerable<long> codes, IEnumerable<string>? words = null, IEnumerable<long>? others = null) =>
        new(database.Set("Coded").EntityType) { ["Id"] = id, ["Codes"] = codes.ToList(), ["Words"] = (words ?? []).ToList(), ["Others"] = (others ?? []).ToList() };

    public static IEnumerable<long> FoundByCode(ILatticeDatabase database, IndexKey key) =>
        database.Set("Coded").Index("ByCode").Find(key).Select(coded => coded.Get<long>("Id")).Order();
}
