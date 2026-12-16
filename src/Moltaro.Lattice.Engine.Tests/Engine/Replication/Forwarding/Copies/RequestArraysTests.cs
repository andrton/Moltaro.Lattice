using System.Buffers.Binary;
using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies;

// A request is sized from the length of its body (OutgoingMessage.SizeRest), so a live request holds arrays of its
// charged length, the body, and of the length prefix its first frame begins with, and nothing more: no piece doubles
// and no last piece is a whole frame.
public sealed class RequestArraysTests
{
    // A body that fills one frame with the length prefix before it.
    private const int OneFrame = Protocol.MaxDataPayload - sizeof(ulong);

    // What a request writes before it knows the length of the rest: its operation ID and the time its call has left.
    private const int Head = ForwardEncoding.IdLength + ForwardEncoding.TimeLeftLength;

    private const int Queued = 128;

    private const int Data = 32 * 1024;

    // An entity of a key and a Binary, whose insert of Data bytes is the request of the measurement of the queue.
    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Item",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Data", "Type": "Binary", "Nullable": true } ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

    [Theory]
    [InlineData(1)]
    [InlineData(32_836)]
    [InlineData(OneFrame)]
    [InlineData(OneFrame + 1)]
    [InlineData(200_000)]
    public void A_request_sized_from_its_length_holds_arrays_of_its_body_and_its_length_prefix_only(int length)
    {
        var body = Pattern(length);
        var head = Math.Min(length, Head);
        var request = new OutgoingMessage();

        request.Write(body.AsSpan(0, head));
        request.SizeRest(length - head);
        request.Write(body.AsSpan(head));
        request.Complete();

        Assert.Equal(length, request.BodyLength);
        Assert.Equal(sizeof(ulong) + length, request.HeldBytes);
        var frames = (sizeof(ulong) + length + Protocol.MaxDataPayload - 1) / Protocol.MaxDataPayload;
        Assert.Equal(frames, request.FrameCount);
        var sent = new List<byte>();
        for (var frame = 0; frame < frames; frame++)
        {
            var payload = request.Frame(frame);
            if (frame < frames - 1)
            {
                Assert.Equal(Protocol.MaxDataPayload, payload.Length);
            }

            sent.AddRange(payload.ToArray());
        }

        Assert.Equal((ulong)length, BinaryPrimitives.ReadUInt64LittleEndian(sent.Take(sizeof(ulong)).ToArray()));
        Assert.Equal(body, sent.Skip(sizeof(ulong)));
    }

    [Fact]
    public async Task Inserts_queued_on_a_child_hold_arrays_of_their_charged_lengths_and_length_prefixes_only()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(Schema);
        using var held = new HeldEngineCallback();
        var requests = new ConcurrentQueue<OutgoingMessage>();
        ChildSender? sender = null;
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            BeforeChildFollowing = held.Hold,
            BeforeChildWriteAdmission = (queue, call) =>
            {
                sender = queue;
                requests.Enqueue(call.Request);
            },
        });
        var items = child.Set("Item");
        var idle = child.Budget.Charged;

        var writes = new List<Task<LatticeWriteResult>>();
        using (held)
        {
            for (var item = 1; item <= Queued; item++)
            {
                writes.Add(items.InsertAsync(new LatticeRecord(items.EntityType) { ["Id"] = (long)item, ["Data"] = new byte[Data] }).AsTask());
            }

            Assert.Equal(Queued, sender!.QueuedCount);
            Assert.Equal(Queued, requests.Count);
            var bodies = requests.Sum(request => request.BodyLength);
            Assert.Equal(idle + bodies + (Queued * UnitEstimate(1)), child.Budget.Charged);
            Assert.All(requests, request => Assert.Equal(sizeof(ulong) + request.BodyLength, request.HeldBytes));
            Assert.Equal(bodies + (Queued * sizeof(ulong)), requests.Sum(request => request.HeldBytes));
        }

        foreach (var write in writes)
        {
            await write.WaitAsync(Bound);
        }

        Assert.Equal(Queued, child.Set("Item").Enumerate().Count());
    }

    private static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        for (var index = 0; index < length; index++)
        {
            bytes[index] = (byte)((index * 31) + 7);
        }

        return bytes;
    }
}
