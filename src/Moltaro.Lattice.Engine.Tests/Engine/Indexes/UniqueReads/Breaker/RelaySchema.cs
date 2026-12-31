using System.Globalization;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker;

// Relay has a slot and the label of that slot, which is compared without case, each in a unique index of its own, and the
// sequence of the write that left it so. Noise is in no index: a write of it moves the position and nothing else.
internal static class RelaySchema
{
    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Relay", "ClrType": "{{typeof(Relay).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Slot", "Type": "Int64" },
                { "Id": 3, "Name": "Label", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                { "Id": 4, "Name": "Turn", "Type": "Int64" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "BySlot", "Fields": [2], "Unique": true },
                { "Id": 2, "Name": "ByLabel", "Fields": [3], "Unique": true }
              ]
            },
            {
              "Id": 2, "Name": "Noise", "ClrType": "{{typeof(Noise).FullName}}",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Turn", "Type": "Int64" } ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

    // The labels of the length given are in the order of their slots, and differ only at their ends.
    public static string LabelOf(long slot, int length, bool upper = false) =>
        slot.ToString("D15", CultureInfo.InvariantCulture).PadLeft(length, upper ? 'X' : 'x');

    // What a relay says of the write that left it so: the sequence of the write and the number of the relay in its batch, from
    // which its revision follows.
    public static long TurnOf(long sequence, int place, int count) => (sequence * 1_000) + RevisionParts.MemberNumber(place, count);

    public static LatticeRevision RevisionOf(long turn, LatticePosition ofTheHistory) =>
        new RevisionParts(ofTheHistory.History, (ulong)(turn / 1_000), RevisionParts.MemberMarkOf((uint)(turn % 1_000), ofTheHistory.Leadership)).Revision;

    public static long SlotOf(string label) => long.Parse(label.AsSpan(label.Length - 15), CultureInfo.InvariantCulture);

    public sealed class Relay
    {
        public long Id { get; set; }

        public long Slot { get; set; }

        public string Label { get; set; } = "";

        public long Turn { get; set; }
    }

    public sealed class Noise
    {
        public long Id { get; set; }

        public long Turn { get; set; }
    }
}
