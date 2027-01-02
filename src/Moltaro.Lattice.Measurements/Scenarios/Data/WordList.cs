using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// A list of words in a group, for what a search pays to ask an entity of many members. A List keeps the words in their
// places, so a scenario knows which member is read first.
internal sealed class WordList
{
    public const string ByGroup = "ByGroup";

    public const string ByWord = "ByWord";

    public long Id { get; set; }

    public int Group { get; set; }

    public List<string> Words { get; set; } = [];

    // With the index over the words, or only with the one of the groups.
    public static LatticeSchema Schema(bool byWord = true) => LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "WordList", "ClrType": "{{typeof(WordList).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Group", "Type": "Int32" },
                { "Id": 3, "Name": "Words", "Type": "List", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "{{ByGroup}}", "Fields": [2] }{{(byWord ? $$""", { "Id": 2, "Name": "{{ByWord}}", "Fields": [[3, "Element"]] }""" : "")}}
              ]
            }
          ]
        }
        """);
}
