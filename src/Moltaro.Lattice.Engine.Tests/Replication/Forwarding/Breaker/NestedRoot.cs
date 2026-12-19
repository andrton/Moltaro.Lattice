using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Replication.Forwarding.Breaker;

// An entity type whose fixed-width values that can be refused lie below the root: in a nullable owned value, one
// under an ordered index and one under none, in the packed elements of a List, in the values of a Map, and in the
// records of a List of owned values that hold a String. Each value of Record is chosen so that its stored bytes
// appear once in the root a child sends, and an invalid value is written over them (Patch).
internal static class NestedRoot
{
    public const uint TypeId = 0x5EFE0003;

    public const long HomeKind = 0x0123456789ABCDEF;

    public const long LineKind = 0x0FEDCBA987654321;

    public const int HomeDay = 0x0031A2B3;

    public const int ListedDay = 0x0032C4D5;

    public const int LineDay = 0x0033E6F7;

    public const decimal Price = 123456789.987654321m;

    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "Enums": [ { "Id": 1, "Name": "Wide", "UnderlyingType": "Int64", "Members": [ { "Name": "Home", "Value": {{HomeKind}} }, { "Name": "Line", "Value": {{LineKind}} } ] } ],
          "OwnedTypes": [
            { "Id": 1, "Name": "Stay", "Fields": [ { "Id": 1, "Name": "Day", "Type": "DateOnly" }, { "Id": 2, "Name": "Kind", "Type": "Enum", "Enum": "Wide" } ] },
            { "Id": 2, "Name": "Line", "Fields": [ { "Id": 1, "Name": "Day", "Type": "DateOnly" }, { "Id": 2, "Name": "Kind", "Type": "Enum", "Enum": "Wide" }, { "Id": 3, "Name": "Note", "Type": "String" } ] }
          ],
          "EntityTypes": [
            {
              "Id": {{TypeId}}, "Name": "Nested",
              "Fields": [
                { "Id": 1, "Name": "Code", "Type": "String" },
                { "Id": 2, "Name": "Home", "Type": "Owned", "OwnedType": "Stay", "Nullable": true },
                { "Id": 3, "Name": "Days", "Type": "List", "Element": { "Type": "DateOnly" } },
                { "Id": 4, "Name": "Prices", "Type": "Map", "Key": { "Type": "Int64" }, "Value": { "Type": "Decimal" } },
                { "Id": 5, "Name": "Lines", "Type": "List", "Element": { "Type": "Owned", "OwnedType": "Line" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByHomeDay", "Fields": [ [2, 1] ] } ]
            }
          ]
        }
        """);

    // The places of the values that can be refused, each with the stored bytes of a value its type refuses.
    public static readonly string[] Places =
        ["owned value under an index", "owned value under none", "List element", "Map value", "record of a List"];

    public static LatticeRecord Record(LatticeEntityType entityType, string code)
    {
        var stay = entityType.GetField("Home").Declaration.OwnedType!;
        var line = entityType.GetField("Lines").Declaration.Element!.OwnedType!;

        return new LatticeRecord(entityType)
        {
            ["Code"] = code,
            ["Home"] = new LatticeOwnedValue(stay) { ["Day"] = DateOnly.FromDayNumber(HomeDay), ["Kind"] = HomeKind },
            ["Days"] = new[] { DateOnly.FromDayNumber(ListedDay) },
            ["Prices"] = new Dictionary<long, decimal> { [7] = Price },
            ["Lines"] = new[] { new LatticeOwnedValue(line) { ["Day"] = DateOnly.FromDayNumber(LineDay), ["Kind"] = LineKind, ["Note"] = "a note" } },
        };
    }

    // Writes over the value of the place a value its type refuses: a date after the last, an enum value outside the
    // members, the flags of a Decimal with the scale 29.
    public static void Patch(byte[] root, string place)
    {
        switch (place)
        {
            case "owned value under an index":
                Overwrite(root, Int32(HomeDay), 0, Int32(DateOnly.MaxValue.DayNumber + 1));
                break;
            case "owned value under none":
                Overwrite(root, Int64(HomeKind), 0, Int64(HomeKind - 1));
                break;
            case "List element":
                Overwrite(root, Int32(ListedDay), 0, Int32(-1));
                break;
            case "Map value":
                var bits = new byte[4 * sizeof(int)];
                decimal.GetBits(Price, MemoryMarshal.Cast<byte, int>(bits.AsSpan()));
                Overwrite(root, bits[..12], 12, Int32(29 << 16));
                break;
            default:
                Overwrite(root, Int64(LineKind), 0, Int64(LineKind + 1));
                break;
        }
    }

    private static void Overwrite(byte[] root, byte[] found, int offset, byte[] bytes) =>
        bytes.CopyTo(root, MarkedRoot.OnlyPlaceOf(root, found, "the value") + offset);

    private static byte[] Int64(long value)
    {
        var bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] Int32(int value)
    {
        var bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }
}
