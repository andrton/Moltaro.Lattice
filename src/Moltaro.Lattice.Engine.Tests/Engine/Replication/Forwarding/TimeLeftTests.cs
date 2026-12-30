using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// When the sender of a child takes a call, it writes into the head of its request the time the call has left:
// its SlowPeerTimeout less the time it waited on the child's clock of delivery
// (docs/design/milestone-1-engine-contract.md, "A write through a child"). The send of the first request is
// held while the second waits in the queue and the clock moves.
public sealed class TimeLeftTests
{
    [Fact]
    public async Task The_sender_writes_into_the_request_head_the_time_its_call_has_left_when_it_takes_the_call()
    {
        var time = new ControlledTime();
        var waited = TimeSpan.FromMilliseconds(300);
        var heads = new ConcurrentQueue<long>();
        using var held = new HeldEngineCallback();
        ChildSender? sender = null;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            DeliveryTime = time,
            BeforeChildWriteAdmission = (queue, _) => sender = queue,
            ChildSocketSend = SendAsync,
        });
        var pieces = child.Set<PieceSchema.Piece>();

        var first = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        await held.ReachedAsync(first);
        var second = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
        Assert.Equal(1, sender!.QueuedCount);
        time.Advance(waited);
        held.Release();

        await Task.WhenAll(first, second).WaitAsync(Bound);
        Assert.Equal([Interval.Ticks, (Interval - waited).Ticks], heads);

        // Each request of this test is one frame.
        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            foreach (var frame in WireFrame.TakeAll(bytes.Span).Where(frame => frame.Kind == FrameKindEnum.WriteRequest))
            {
                var body = ForwardPayload.BodyOf([frame]);
                heads.Enqueue(BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(ForwardPayload.OperationIdLength)));
                if (heads.Count == 1)
                {
                    await held.HoldAsync();
                }
            }

            await LoopbackLink.SendAsync(socket, bytes, token);
            return bytes.Length;
        }
    }
}
