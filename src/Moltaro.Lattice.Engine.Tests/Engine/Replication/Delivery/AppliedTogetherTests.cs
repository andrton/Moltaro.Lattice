using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// Acknowledgements a master receives together release the history in one step (milestone contract, "The
// tail of the children"): the receiver gives the tail only the newest of the Applied frames it holds, one
// hold of the lock of the writes for all of them, and still checks each frame against the one before it, so
// that a wrong one in the middle ends the connection as AppliedTests says. The child is made by hand
// (Peer): it loads, is sent five transactions and acknowledges them in one send of its socket while the
// test holds the lock of the writes. EngineTestInputs.BeforeMasterAcknowledgement tells each hold.
public sealed class AppliedTogetherTests
{
    private const int Written = 5;

    [Fact]
    public async Task Master_gives_the_tail_acknowledgements_received_together_in_one_hold_of_the_lock_of_the_writes()
    {
        var acknowledgements = new List<ulong>();
        var counting = false;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            BeforeMasterAcknowledgement = sequence =>
            {
                lock (acknowledgements)
                {
                    if (Volatile.Read(ref counting))
                    {
                        acknowledgements.Add(sequence);
                    }
                }
            },
        });
        using var child = await LoadedChildAsync(master);
        var sequences = await WriteAsync(master, child);
        var delivery = master.Parts!.Delivery;

        Volatile.Write(ref counting, true);

        using (HeldWrites.Start(delivery.Writes))
        {
            await child.SendAppliedTogetherAsync(sequences);
            await Eventually.HoldsAsync(() => Count(acknowledgements) > 0, "The master did not take up the acknowledgements.");
        }

        await ReplicationNodes.WaitForAcknowledgementAsync(master);

        lock (acknowledgements)
        {
            Assert.Equal([sequences[^1]], acknowledgements);
        }
    }

    [Fact]
    public async Task Master_ends_the_connection_of_a_child_whose_acknowledgements_received_together_go_back_in_the_middle()
    {
        var delivery = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { DeliveryTime = delivery });
        using var child = await LoadedChildAsync(master);
        var sequences = await WriteAsync(master, child);

        // Each frame but the middle one comes after every one before it; the last is the newest.
        await child.SendAppliedTogetherAsync(sequences[1], sequences[0], sequences[^1]);

        await child.ReceiveUntilTheEndAsync();
        await NothingRegistered.ExpectAsync(master, 100, delivery);
    }

    // The child sends an Applied and the first frame of a request whose piece the master cannot hold, in one send of its
    // socket (LoadedPeer): the master gives the tail the Applied before it takes the request, so the history is
    // acknowledged while the piece waits and the reading of the connection is paused.
    [Fact]
    public async Task Master_acknowledges_an_Applied_received_with_a_request_whose_piece_waits_for_memory()
    {
        var attempts = 0;
        await using var master = await LoadedPeer.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = MarkedRoot.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            MemoryLimit = 16L * InstanceBudget.Segment,
        }, new EngineTestInputs { BeforeForwardedPieceReservation = _ => Interlocked.Increment(ref attempts) });

        // The connection of the child that supplied the Hello releases its buffers when the master sees it go; a release
        // after the room is left would wake the piece and give it room.
        using var child = await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));
        var marked = master.Set("Marked");
        var written = await marked.UpsertAsync(MarkedRoot.RecordOf(marked.EntityType, "acknowledged"));
        var sequence = PositionSequence.Of(written.Position);
        await child.Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction && TransactionPayload.SequenceOf(frame) == sequence);
        var delivery = master.Parts!.Delivery;
        Assert.True(PendingBytes(delivery) > 0, "The master holds no history for the child to acknowledge.");

        using (LoadRoom.Leave(master, 0))
        {
            var next = child.Peer.NextStreamSequence;
            var request = child.RequestFrames(1, new byte[2 * Protocol.MaxDataPayload], firstSequence: next + 1);

            await child.Peer.SendBytesAsync((byte[])[.. Peer.AppliedFrame(sequence, next).Bytes, .. request[0].Bytes], completedFrames: 2);

            // The hook runs as the piece joins the line, before the piece is marked as the waiter of the budget.
            await Eventually.HoldsAsync(() => master.Budget.HasWaiter, "The master did not take up the piece of the request.");
            await Eventually.HoldsAsync(() => PendingBytes(delivery) == 0, "The master did not give the tail the Applied received with the request.");
            Assert.Equal(1, Volatile.Read(ref attempts));
            Assert.True(master.Budget.HasWaiter, "The piece no longer waits in the line of memory.");
        }
    }

    private static long PendingBytes(DeliveryTail delivery)
    {
        lock (delivery.Writes)
        {
            return delivery.PendingBytes;
        }
    }

    // A child made by hand that has loaded the master and is its only child.
    private static async Task<Peer> LoadedChildAsync(EngineDatabase master)
    {
        await Pieces.InsertAsync(master, 1, 1, dataBytes: 16);
        var handshake = await Handshake.RecordAsync(master);
        var child = await Peer.ConnectAsync(master.ListenUri!);

        await child.SendAsync(handshake.Hello);
        await child.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);

        var delivery = master.Parts!.Delivery;
        await Eventually.HoldsAsync(() =>
        {
            lock (delivery.Writes)
            {
                return delivery.CursorCount == 1;
            }
        }, "The child of the handshake is still registered on the master.");

        return child;
    }

    // Writes the pieces and returns the sequences of their transactions once the child has received them all.
    private static async Task<ulong[]> WriteAsync(EngineDatabase master, Peer child)
    {
        var sequences = new ulong[Written];

        for (var index = 0; index < Written; index++)
        {
            var inserted = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(10 + index, name: 8));

            sequences[index] = PositionSequence.Of(inserted.Position);
        }

        await child.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction && TransactionPayload.SequenceOf(frame) == sequences[^1]);
        return sequences;
    }

    private static int Count(List<ulong> acknowledgements)
    {
        lock (acknowledgements)
        {
            return acknowledgements.Count;
        }
    }
}
