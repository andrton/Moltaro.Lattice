using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Positions;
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
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        using var child = await LoadedChildAsync(master);
        var sequences = await WriteAsync(master, child);

        // Each frame but the middle one comes after every one before it; the last is the newest.
        await child.SendAppliedTogetherAsync(sequences[1], sequences[0], sequences[^1]);

        await child.ReceiveUntilTheEndAsync();
        await NothingRegistered.ExpectAsync(master, 100);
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
