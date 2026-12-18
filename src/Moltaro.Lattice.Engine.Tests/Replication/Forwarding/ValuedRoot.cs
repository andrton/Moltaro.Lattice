using System.Buffers.Binary;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Tests.Replication.Forwarding;

// An entity type with a field of each fixed-width type whose stored bytes can hold a value the type refuses:
// Decimal, DateTimeOffset, DateOnly, TimeOnly, Boolean and Enum, each once under an ordered index and once under none.
// A root of it is found in the bytes a child sends by its Marker, an Int64 whose eight bytes appear once, and a
// field stands as far from Marker as the stored layout puts it (MarkedRoot). The stored forms are those of
// Storage.Values.StoredScalars.
internal static class ValuedRoot
{
    public const uint TypeId = 0x5EFE0002;

    public const long Marker = 0x0123456789ABCDEF;

    public static readonly string[] Types = ["Decimal", "DateTimeOffset", "DateOnly", "TimeOnly", "Boolean", "Enum"];

    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "Enums": [ { "Id": 1, "Name": "Level", "UnderlyingType": "UInt8", "Members": [ { "Name": "Low", "Value": 1 }, { "Name": "High", "Value": 2 } ] } ],
          "EntityTypes": [
            {
              "Id": {{TypeId}}, "Name": "Valued",
              "Fields": [
                { "Id": 1, "Name": "Code", "Type": "String" },
                { "Id": 2, "Name": "Marker", "Type": "Int64" },
                { "Id": 3, "Name": "IndexedDecimal", "Type": "Decimal" },
                { "Id": 4, "Name": "PlainDecimal", "Type": "Decimal" },
                { "Id": 5, "Name": "IndexedDateTimeOffset", "Type": "DateTimeOffset" },
                { "Id": 6, "Name": "PlainDateTimeOffset", "Type": "DateTimeOffset" },
                { "Id": 7, "Name": "IndexedDateOnly", "Type": "DateOnly" },
                { "Id": 8, "Name": "PlainDateOnly", "Type": "DateOnly" },
                { "Id": 9, "Name": "IndexedTimeOnly", "Type": "TimeOnly" },
                { "Id": 10, "Name": "PlainTimeOnly", "Type": "TimeOnly" },
                { "Id": 11, "Name": "IndexedBoolean", "Type": "Boolean" },
                { "Id": 12, "Name": "PlainBoolean", "Type": "Boolean" },
                { "Id": 13, "Name": "IndexedEnum", "Type": "Enum", "Enum": "Level" },
                { "Id": 14, "Name": "PlainEnum", "Type": "Enum", "Enum": "Level" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByDecimal", "Fields": [3] },
                { "Id": 2, "Name": "ByDateTimeOffset", "Fields": [5] },
                { "Id": 3, "Name": "ByDateOnly", "Fields": [7] },
                { "Id": 4, "Name": "ByTimeOnly", "Fields": [9] },
                { "Id": 5, "Name": "ByBoolean", "Fields": [11] },
                { "Id": 6, "Name": "ByEnum", "Fields": [13] }
              ]
            }
          ]
        }
        """);

    public static LatticeEntityType EntityType => Schema.EntityTypes.Single();

    // A record whose every value is valid and other than the stored bytes of zero.
    public static LatticeRecord Record(LatticeEntityType entityType, string code)
    {
        var record = new LatticeRecord(entityType)
        {
            ["Code"] = code,
            ["Marker"] = Marker,
        };

        foreach (var placement in new[] { "Indexed", "Plain" })
        {
            record[placement + "Decimal"] = 12.5m;
            record[placement + "DateTimeOffset"] = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            record[placement + "DateOnly"] = new DateOnly(2026, 12, 18);
            record[placement + "TimeOnly"] = new TimeOnly(10, 0);
            record[placement + "Boolean"] = true;
            record[placement + "Enum"] = (byte)2;
        }

        return record;
    }

    // The stored bytes of each value the type refuses: a Decimal whose flags give a scale above 28 or set a bit
    // other than the sign and the scale, an instant, a date or a time of day out of range, a Boolean other than 0
    // and 1, and an Enum value outside the members of its enum type. Each is written over the bytes of the field of
    // that type.
    public static IEnumerable<(string Type, string Value, byte[] Bytes)> InvalidValues()
    {
        yield return ("Decimal", "scale 29", DecimalWithFlags(29 << 16));
        yield return ("Decimal", "flags outside the sign and the scale", DecimalWithFlags(1));
        yield return ("DateTimeOffset", "after the last instant", Int64(DateTimeOffset.MaxValue.UtcTicks + 1));
        yield return ("DateTimeOffset", "before the first instant", Int64(-1));
        yield return ("DateOnly", "after the last date", Int32(DateOnly.MaxValue.DayNumber + 1));
        yield return ("DateOnly", "before the first date", Int32(-1));
        yield return ("TimeOnly", "a whole day", Int64(TimeSpan.TicksPerDay));
        yield return ("TimeOnly", "before midnight", Int64(-1));
        yield return ("Boolean", "2", [2]);
        yield return ("Boolean", "255", [255]);
        yield return ("Enum", "outside its members", [3]);
    }

    // Writes the bytes over the field of the root, which the bytes hold once with its Marker.
    public static void Overwrite(byte[] root, string field, byte[] bytes)
    {
        var layout = RootLayout.Compile(EntityType, Schema);
        Assert.True(EntityType.TryGetField("Marker", out var marker));
        Assert.True(EntityType.TryGetField(field, out var target));

        var markerAt = MarkedRoot.OnlyPlaceOf(root, BitConverter.GetBytes(Marker), "the marker");
        var at = markerAt + (layout.StoredFieldOf(target).Offset - layout.StoredFieldOf(marker).Offset);
        Assert.Equal(bytes.Length, layout.StoredFieldOf(target).Width);

        bytes.CopyTo(root, at);
    }

    // The integers of decimal.GetBits of 12.5 with the flags given: 125, 0, 0, flags.
    private static byte[] DecimalWithFlags(int flags)
    {
        var bytes = new byte[4 * sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 125);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(3 * sizeof(int)), flags);

        return bytes;
    }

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
