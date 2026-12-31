using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// Berth has a number and three texts that follow from it, all four in one unique index, and the write that left it so
// (Relays.RelaySchema.TurnOf). The widest entries are four to a leaf, so a few writes split and merge leaves, empty them and
// give the tree a level or take one away. The numbers of three figures or fewer have wide and narrow entries, the others wide.
internal static class LeafSchema
{
    public const string ByNumber = "ByNumber";

    public const int WideEntriesOfALeaf = 4;

    private static readonly string Wide = new('w', 64);

    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Berth", "ClrType": "{{typeof(Berth).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Number", "Type": "Int64" },
                { "Id": 3, "Name": "First", "Type": "String" },
                { "Id": 4, "Name": "Second", "Type": "String" },
                { "Id": 5, "Name": "Third", "Type": "String" },
                { "Id": 6, "Name": "Turn", "Type": "Int64" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByNumber", "Fields": [2, 3, 4, 5], "Unique": true } ]
            }
          ]
        }
        """);

    public static Berth Of(long id, long number, long turn = 0) => new()
    {
        Id = id,
        Number = number,
        First = TextOf(number),
        Second = TextOf(number),
        Third = TextOf(number),
        Turn = turn,
    };

    public static IndexKey KeyOf(long number) => IndexKey.Equal(number, TextOf(number), TextOf(number), TextOf(number));

    public static IndexTree<long> TreeOf(EngineDatabase node) => IndexTree<long>.Of(node, "Berth", ByNumber);

    private static string TextOf(long number) => number >= 1_000 || number % 3 != 0 ? Wide : "";

    public sealed class Berth
    {
        public long Id { get; set; }

        public long Number { get; set; }

        public string First { get; set; } = "";

        public string Second { get; set; } = "";

        public string Third { get; set; } = "";

        public long Turn { get; set; }
    }
}
