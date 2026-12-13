using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.Engine.Tests.Replication.Forwarding.ForwardPayload;

namespace Moltaro.Lattice.Engine.Tests.Replication.Forwarding;

public sealed class CompositeWireTests
{
    private static LatticeSchema Schema() => LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Entry",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Guid" },
                { "Id": 2, "Name": "Left", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                { "Id": 3, "Name": "Right", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                { "Id": 4, "Name": "Number", "Type": "Int8" }
              ],
              "PrimaryKey": [2,4,1,3]
            }
          ]
        }
        """);

    [Fact]
    public void The_scalar_integer_key_keeps_eight_little_endian_bytes_even_for_one_byte_of_storage()
    {
        var schema = LatticeSchema.Compile("""
            { "EntityTypes": [ { "Id": 1, "Name": "Entry",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int8" } ], "PrimaryKey": [1] } ] }
            """);
        var keys = new PrimaryKeys(schema.EntityTypes[0], schema.StringEncoding, 0);
        var key = EntityKey.OfInteger(LatticeFieldTypeEnum.Int8, -128);
        var output = new ArrayBufferWriter<byte>();
        keys.WriteKey(key, output);
        Assert.Equal(8L, keys.KeyLength(key));
        Assert.Equal(KeyOf(-128L), output.WrittenSpan.ToArray());
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void Ordered_parts_consume_exactly_one_key_and_reject_bad_lengths_text_and_integers()
    {
        Assert.Equal(8, Protocol.WireFormat);
        var schema = Schema();
        var keys = new PrimaryKeys(schema.EntityTypes[0], schema.StringEncoding, 0);
        var guid = Guid.NewGuid();
        var expected = Bytes("a\0b", -128, guid, "😀");
        byte[] framed = [.. expected, 99];
        var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(framed));
        var key = keys.ReadKey(ref reader);
        Assert.Equal(1, reader.Remaining);
        Assert.Equal((long)expected.Length, keys.KeyLength(key));
        var output = new ArrayBufferWriter<byte>();
        keys.WriteKey(key, output);
        Assert.Equal(expected, output.WrittenSpan.ToArray());

        foreach (var cut in Enumerable.Range(0, expected.Length))
        {
            Invalid(expected[..cut]);
        }

        Invalid(Bytes("a\0b", -129, guid, "😀"));
        Invalid(Bytes("a\0b", 128, guid, "😀"));
        var length = (byte[])expected.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(length.AsSpan(7 + 8 + 16), int.MaxValue);
        Invalid(length);
        expected[^1] = 0xff;
        Invalid(expected);

        void Invalid(byte[] bytes)
        {
            var refusal = Assert.Throws<LatticeException>(() =>
            {
                var input = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));
                keys.ReadKey(ref input);
            });
            Assert.Equal(LatticeErrorEnum.ValidationFailed, refusal.Error);
        }
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("South", "West", true)]
    [InlineData("south", "West", false)]
    [InlineData("South", "WEST", false)]
    [InlineData("ſouth", "West", false)]
    [InlineData("South", "Weſt", false)]
    public async Task A_forwarded_full_root_must_spell_both_parts_exactly_as_its_envelope(string left, string right, bool accepted)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(Schema());
        var records = master.Set("Entry");
        var guid = Guid.NewGuid();
        await records.InsertAsync(new LatticeRecord(records.EntityType)
        {
            ["Id"] = guid,
            ["Left"] = "South",
            ["Right"] = "West",
            ["Number"] = -1,
        });
        var key = PrimaryKey.Create("south", -1, guid, "west");
        Assert.True(records.TryGet(key, out _, out var before));
        using var peer = await LoadedPeer.ConnectAsync(master);
        var request = Request(Upsert, 1, Bytes(left, -1, guid, right), peer.Root);
        await peer.SendRequestAsync(1, request, framePayload: 11);
        var reply = await peer.ReceiveReplyOrTheEndAsync(1);
        Assert.True(records.TryGet(key, out _, out var after));
        if (accepted)
        {
            Assert.NotNull(reply);
            Assert.Null(reply.Refusal);
            Assert.NotEqual(before, after);
        }
        else
        {
            Assert.Null(reply);
            Assert.Equal(before, after);
        }
    }

    private static byte[] Bytes(string first, long number, Guid id, string last) =>
        [.. KeyOf(first), .. KeyOf(number), .. id.ToByteArray(), .. KeyOf(last)];
}
