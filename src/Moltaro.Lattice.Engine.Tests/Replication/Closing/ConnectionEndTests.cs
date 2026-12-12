using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Closing;

// The close of a master and its connections (docs/design/milestone-1-engine-contract.md, "Replication
// transport and initial loading"): once its admitted writes have ended, the master sends each child the
// replies it recorded, shuts down its sending side, which the child reads as the end of the stream (not a
// reset), and waits until the child has ended its side. One deadline bounds the wait for all
// connections together.
// Two peers load the master, read its end of stream and never end their own sides.
//
// What a closing master sends on a connection, in its order (same section): the replies it recorded, then
// what the tail holds for that child, then exactly one frame Closed, then the end of its sending side; a
// request that arrives after Closed is read and dropped, with no reply. A child made by hand (LoadedPeer)
// forwards an upsert that the persistence step of the master holds (HeldPersistence) while the master
// begins to close, and reads to the end.
public sealed class ConnectionEndTests
{
    [Fact(Skip = ReplicationNodes.DeliveryPending)]
    public async Task Close_ends_both_sides_in_order_and_resets_the_remaining_connections_at_one_shared_deadline()
    {
        var time = new ControlledTime();
        var timeout = TimeSpan.FromSeconds(9);
        await using var master = await DeliveryMaster.OpenAsync(timeout: timeout, inputs: new EngineTestInputs { DeliveryTime = time });
        await Pieces.InsertAsync(master, 1, 1, dataBytes: 16);
        var handshake = await Handshake.RecordAsync(master);
        using var first = await Peer.ConnectAsync(master.ListenUri!);
        using var second = await Peer.ConnectAsync(master.ListenUri!);

        foreach (var child in new[] { first, second })
        {
            await child.SendAsync(handshake.Hello);
            await child.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        }

        var firstEnd = first.EndedInOrderAsync();
        var secondEnd = second.EndedInOrderAsync();
        var closing = master.CloseAsync().AsTask();

        Assert.True(await firstEnd, "The master reset the connection of the first child instead of ending its side in order.");
        Assert.True(await secondEnd, "The master reset the connection of the second child instead of ending its side in order.");

        await Eventually.HoldsAsync(() => time.ArmedTimers == 1, "The master did not arm one shared close deadline.");
        var tick = TimeSpan.FromTicks(1);
        time.Advance(timeout - tick);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.False(closing.IsCompleted);

        time.Advance(tick);
        Assert.Equal(1, time.DeliverDueTimers());
        await closing.WaitAsync(Bound);
        Assert.Equal(0, time.LiveTimers);
    }

    [Fact]
    public async Task Closing_master_sends_the_replies_then_the_tail_then_one_Closed_then_the_end_and_answers_no_request_after_Closed()
    {
        var storage = new HeldPersistence(holding: false);
        var master = await LoadedPeer.OpenMasterAsync(inputs: new EngineTestInputs { Persistence = storage });

        try
        {
            using var child = await LoadedPeer.ConnectAsync(master);

            storage.Hold();
            await child.SendRequestAsync(1, child.UpsertOfCode());
            await storage.NextAsync();
            var closing = master.CloseAsync().AsTask();
            storage.ReleaseAll();

            var frames = (await child.Peer.ReceiveUntilAsync(frame => frame.Kind == ForwardPayload.Closed)).ToList();
            var reply = frames.FindIndex(frame => frame.Kind == ForwardPayload.WriteReply && frame.CorrelationId == 1);
            var transaction = frames.FindIndex(frame => frame.Kind == FrameKindEnum.Transaction);

            Assert.True(reply >= 0, "The master sent no reply to the upsert.");
            Assert.True(transaction > reply, "The master sent the transaction of the upsert before its reply, or none.");
            Assert.Equal(0UL, frames[^1].CorrelationId);
            Assert.Empty(frames[^1].Payload);

            await child.SendRequestAsync(2, LoadedPeer.DeleteOfCode());
            var (afterClosed, inOrder) = await child.Peer.ReceiveToTheEndAsync();
            var sent = frames.Concat(afterClosed).ToList();

            // Everything the master sent after the load to the end of its side: one Closed, the last.
            Assert.Single(sent, frame => frame.Kind == ForwardPayload.Closed);
            Assert.Equal(ForwardPayload.Closed, sent[^1].Kind);
            Assert.DoesNotContain(sent, frame => frame.Kind == ForwardPayload.WriteReply && frame.CorrelationId == 2);
            Assert.True(inOrder, "The master reset the connection instead of ending its side in order.");

            child.Dispose();
            await closing.WaitAsync(Bound);
        }
        finally
        {
            storage.ReleaseAll();
            await master.CloseAsync().AsTask().WaitAsync(Bound);
        }
    }
}
