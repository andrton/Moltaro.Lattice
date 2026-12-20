using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Memory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies;

// A request is sized from the length of its body (OutgoingMessage.SizeRest), so a live request holds arrays of its
// charged length, the body, and of the length prefix its first frame begins with, and nothing more: no piece doubles,
// no last piece is a whole frame, and a span asked for at the end of a piece leaves no piece short. Every frame but
// the last is full. The writes of every kind at frame boundaries are in ValueBytesTests.
public sealed class RequestArraysTests
{
    // A body that fills one frame with the length prefix before it.
    private const int OneFrame = Protocol.MaxDataPayload - sizeof(ulong);

    // What a request writes before it knows the length of the rest: its operation ID and the time its call has left.
    private const int Head = ForwardEncoding.IdLength + ForwardEncoding.TimeLeftLength;

    private const int Queued = 128;

    // The requests of the same shape measured after a first one, of which the least is the figure.
    private const int Measures = 3;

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

    // Text of two bytes a character, whose writer asks for spans of two bytes (Storage.Roots.ExportedValues).
    private static readonly LatticeSchema WideSchema = LatticeSchema.Compile("""
        {
          "StringEncoding": "Utf16",
          "EntityTypes": [
            {
              "Id": 1, "Name": "Wide",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "String" }, { "Id": 2, "Name": "Text", "Type": "String", "Nullable": true } ],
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
        Assert.Equal(body, Sent(request));
    }

    // A writer asks for a span of a few bytes and may write fewer (ForwardEncoding.WriteMemberHead), or for a whole
    // payload (Storage.Roots.RootWriter.Export); here the first piece has one byte of room left when it asks.
    [Theory]
    [InlineData(2, 2)]
    [InlineData(22, 9)]
    [InlineData(300, 300)]
    public void A_span_asked_for_at_the_end_of_a_piece_is_given_whole_and_leaves_no_piece_short(int asked, int written)
    {
        var length = 2 * OneFrame;
        var body = Pattern(length);
        var before = OneFrame - 1;
        var request = new OutgoingMessage();

        request.Write(body.AsSpan(0, Head));
        request.SizeRest(length - Head);
        request.Write(body.AsSpan(Head, before - Head));
        var span = request.GetSpan(asked);
        Assert.True(span.Length >= asked, $"A span of {asked} bytes was asked for and {span.Length} were given.");
        body.AsSpan(before, written).CopyTo(span);
        request.Advance(written);
        request.Write(body.AsSpan(before + written));
        request.Complete();

        Assert.Equal(length, request.BodyLength);
        Assert.Equal(sizeof(ulong) + length, request.HeldBytes);
        Assert.Equal(body, Sent(request));
    }

    // The first piece of a request is borrowed from the shared pool until the request is sized, so that a request sized
    // from its start allocates the message, its list of pieces and the sized piece alone. The first use of the pool on a
    // thread is a cost of the thread, not of the request: a first request warms it, and the least of three requests is
    // the figure (Measured).
    [Fact]
    public void A_request_sized_from_its_start_allocates_the_message_its_list_and_its_sized_piece_and_nothing_more()
    {
        SizedRequest();

        var allocated = Measured(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var request = new OutgoingMessage();
            request.Write(stackalloc byte[Head]);

            request.SizeRest(100);

            return GC.GetAllocatedBytesForCurrentThread() - before;
        });

        var expected = RuntimeLayout.ObjectBytes(typeof(OutgoingMessage)) + RuntimeLayout.ObjectBytes(typeof(List<byte[]>))
            + RuntimeLayout.ArrayBytes(typeof(byte), sizeof(ulong) + Head + 100);
        Assert.Equal(expected, allocated);
    }

    // A status request is completed without being sized: it too holds only arrays of its charged length.
    [Fact]
    public void A_request_completed_without_sizing_holds_arrays_of_its_body_and_its_length_prefix_only()
    {
        var body = Pattern(Head + 17);
        var request = new OutgoingMessage();

        request.Write(body);
        request.Complete();

        Assert.Equal(sizeof(ulong) + body.Length, request.HeldBytes);
        Assert.Equal(body, Sent(request));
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

    // The text is the last of the body; with a key of one character or of two its bytes start at an odd place in one
    // of the two, so that a span of two bytes is asked for where its piece has one byte of room left. The length of
    // the text puts the end of the body one byte before the end of the third frame or at it.
    [Fact]
    public async Task A_wide_text_whose_spans_meet_the_end_of_a_piece_arrives_whole_from_a_request_of_its_charged_length()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(WideSchema);
        long body = 0;
        long held = 0;
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            BeforeChildWriteAdmission = (_, call) =>
            {
                body = call.Request.BodyLength;
                held = call.Request.HeldBytes;
            },
        });
        var wide = child.Set("Wide");
        var requests = new List<(long Body, long Held, long Start)>();

        foreach (var key in new[] { "k", "kk" })
        {
            const int Probe = 50_000;
            await wide.UpsertAsync(new LatticeRecord(wide.EntityType) { ["Id"] = key, ["Text"] = Text(Probe, 0) }).AsTask().WaitAsync(Bound);
            var characters = Probe + (int)((((3L * Protocol.MaxDataPayload) - sizeof(ulong)) - body) / sizeof(char));
            var text = Text(characters, key.Length);

            await wide.UpsertAsync(new LatticeRecord(wide.EntityType) { ["Id"] = key, ["Text"] = text }).AsTask().WaitAsync(Bound);

            Assert.InRange(sizeof(ulong) + body, (3L * Protocol.MaxDataPayload) - 1, 3L * Protocol.MaxDataPayload);
            Assert.Equal(text, wide.Get(key)?["Text"]);
            Assert.Equal(text, master.Set("Wide").Get(key)?["Text"]);
            requests.Add((body, held, sizeof(ulong) + body - (sizeof(char) * (long)characters)));
        }

        Assert.Contains(requests, request => request.Start % 2 == 1);
        Assert.All(requests, request => Assert.Equal(sizeof(ulong) + request.Body, request.Held));
    }

    // A delete is sized from its key and a batch from its members before they are written, so the child allocates the
    // pieces of the request once: from the call to its admission, what the request holds and at most the overhead more.
    // The first piece is borrowed from the shared pool, which keeps an array returned on a thread for that thread. On a
    // thread that holds none, and an await may move the test to one, the pool allocates it, a cost of the thread and not
    // of the request, so each call follows a rent and a return of a first piece on its own thread. A first request takes
    // the one-time costs of the path, and the least of three is the figure, since a collection under high memory pressure
    // empties the pool of every thread. The overhead is above the least measured on the workstation, 630 bytes for the
    // delete and 1,016 for the batch, by less than a first piece of 512 bytes would add.
    [Theory]
    [InlineData("a delete with a long key", 1_024)]
    [InlineData("a batch with a long update", 1_280)]
    public async Task A_request_sized_from_its_key_or_its_members_allocates_its_pieces_once(string write, int overhead)
    {
        const int Characters = 100_000;

        await using var master = await ReplicationNodes.OpenMasterAsync(WideSchema);
        await master.Set("Wide").InsertAsync(new LatticeRecord(master.Set("Wide").EntityType) { ["Id"] = "k" });
        var thread = 0;
        long before = 0;
        long allocated = -1;
        long held = 0;
        var beyond = new List<(long Allocated, long Held)>();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            BeforeChildWriteAdmission = (_, call) =>
            {
                if (Environment.CurrentManagedThreadId == thread)
                {
                    allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                }

                held = call.Request.HeldBytes;
            },
        });
        await child.WaitForPositionAsync(master.Position, Bound);
        var wide = child.Set("Wide");
        var key = Text(Characters, 0);

        for (var request = 0; request <= Measures; request++)
        {
            var batch = child.CreateWriteBatch();
            var update = wide.CreateUpdate("k");
            update.Assign("Text", Text(Characters, 1 + (request % 2)));
            batch.Update(update);
            allocated = -1;

            ArrayPool<byte>.Shared.Return(ArrayPool<byte>.Shared.Rent(OutgoingMessage.FirstCapacity));
            thread = Environment.CurrentManagedThreadId;
            before = GC.GetAllocatedBytesForCurrentThread();
            var writing = write == "a delete with a long key" ? wide.DeleteAsync(key) : batch.CommitAsync();
            await writing.AsTask().WaitAsync(Bound);

            Assert.True(allocated >= 0, "The request was not admitted on the thread of its call.");
            if (request > 0)
            {
                beyond.Add((allocated, held));
            }
        }

        var (least, itsHeld) = beyond.MinBy(measure => measure.Allocated - measure.Held);
        Assert.True(least <= itsHeld + overhead,
            $"The child allocated at least {least:N0} bytes from the call of {write} to its admission, where its request holds {itsHeld:N0}.");
    }

    // The frames of a complete request, each but the last full, as the sender reads them: the length prefix of the
    // body, which the test checks, and the body, which it returns.
    private static byte[] Sent(OutgoingMessage request)
    {
        var frames = (int)((sizeof(ulong) + request.BodyLength + Protocol.MaxDataPayload - 1) / Protocol.MaxDataPayload);
        Assert.Equal(frames, request.FrameCount);
        var sent = new List<byte>();
        for (var frame = 0; frame < frames; frame++)
        {
            var payload = new byte[request.FrameLength(frame)];
            request.CopyFrame(frame, payload);
            if (frame < frames - 1)
            {
                Assert.Equal(Protocol.MaxDataPayload, payload.Length);
            }

            sent.AddRange(payload);
        }

        Assert.Equal((ulong)request.BodyLength, BinaryPrimitives.ReadUInt64LittleEndian(sent.Take(sizeof(ulong)).ToArray()));
        return [.. sent.Skip(sizeof(ulong))];
    }

    // The least of the measures of three requests of the same shape.
    private static long Measured(Func<long> measure) => Enumerable.Range(0, Measures).Min(_ => measure());

    private static void SizedRequest()
    {
        var request = new OutgoingMessage();

        request.Write(stackalloc byte[Head]);
        request.SizeRest(0);
        request.Complete();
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

    private static string Text(int length, int seed) => string.Create(length, seed, static (chars, first) =>
    {
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = (char)('a' + ((index + first) % 26));
        }
    });
}
