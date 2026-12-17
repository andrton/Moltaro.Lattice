using Moltaro.Lattice.Access;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies.Breaker;

// Probes of the breaker, target 5. A single write sizes its request once the length of its rest is known, after its
// key (OutgoingMessage.SizeRest), so a key that ends near or beyond the end of the first frame is written before the
// request is sized. Inserts, updates, replaces and deletes of such keys arrive byte for byte, and the request holds
// arrays of its body and the length prefix only.
public sealed class LongKeyRequestProbes
{
    private const int FrameBytes = Protocol.MaxDataPayload;

    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Keyed",
              "Fields": [ { "Id": 1, "Name": "Key", "Type": "String" }, { "Id": 2, "Name": "Data", "Type": "Binary", "Nullable": true } ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

    private long _body;

    private long _held;

    [Theory]
    [InlineData(FrameBytes - 200)]
    [InlineData(FrameBytes - 60)]
    [InlineData(FrameBytes - 30)]
    [InlineData(FrameBytes)]
    [InlineData(FrameBytes + 1)]
    [InlineData((2 * FrameBytes) + 5)]
    public async Task Every_byte_of_a_write_whose_key_ends_near_the_end_of_a_frame_arrives_and_its_request_holds_its_body(int keyLength)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            BeforeChildWriteAdmission = (_, call) =>
            {
                Volatile.Write(ref _body, call.Request.BodyLength);
                Volatile.Write(ref _held, call.Request.HeldBytes);
            },
        });
        var items = child.Set("Keyed");
        var key = Text(keyLength);

        await WriteAsync(child, items.InsertAsync(Record(items.EntityType, key, Bytes(1_000, 1))));
        Expect(master, child, key, Bytes(1_000, 1));

        var update = items.CreateUpdate(key);
        update.Assign("Data", Bytes(3_000, 2));
        await WriteAsync(child, update.CommitAsync());
        Expect(master, child, key, Bytes(3_000, 2));

        await WriteAsync(child, items.ReplaceAsync(Record(items.EntityType, key, Bytes(FrameBytes, 3))));
        Expect(master, child, key, Bytes(FrameBytes, 3));

        await WriteAsync(child, items.DeleteAsync(key));
        Assert.Null(master.Set("Keyed").Get(key));
        Assert.Null(child.Set("Keyed").Get(key));
    }

    private async Task WriteAsync(EngineDatabase child, ValueTask<LatticeWriteResult> writing)
    {
        var written = await writing.AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound);
        Assert.Equal(sizeof(ulong) + Volatile.Read(ref _body), Volatile.Read(ref _held));
    }

    private static void Expect(EngineDatabase master, EngineDatabase child, string key, byte[] data)
    {
        foreach (var node in new[] { master, child })
        {
            var stored = node.Set("Keyed").Get(key);
            Assert.NotNull(stored);
            Assert.Equal(key, stored["Key"]);
            Assert.True(data.AsSpan().SequenceEqual(Assert.IsType<byte[]>(stored["Data"])), "The data differs.");
        }
    }

    private static LatticeRecord Record(LatticeEntityType keyed, string key, byte[] data) => new(keyed) { ["Key"] = key, ["Data"] = data };

    private static string Text(int length) => string.Create(length, 0, static (chars, _) =>
    {
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = (char)('a' + (index % 26));
        }
    });

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        for (var index = 0; index < length; index++)
        {
            bytes[index] = (byte)((index * 31) + seed);
        }

        return bytes;
    }
}
