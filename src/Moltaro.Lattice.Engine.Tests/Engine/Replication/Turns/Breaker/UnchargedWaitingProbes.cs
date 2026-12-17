using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;

// Probes of the breaker, target 3: until its turn a connection holds only buffers the size of a handshake, not
// charged (decision "S33 buffers of a connection before its turn": "A waiting or stalled connection then cannot
// make a write fail"). The budget is filled to 64 KiB short of its limit, less than the full buffers of one
// connection; many stalled handshakes, partial Hellos and children waiting for a turn then come, and a freed
// turn sends Waiting to all of them.
public sealed class UnchargedWaitingProbes
{
    private const long Limit = 8L * InstanceBudget.Segment;

    [Fact]
    public async Task Many_stalled_and_waiting_connections_beside_a_full_budget_do_not_move_the_charge_and_a_write_that_fits_succeeds()
    {
        using var replies = new HeldReplies();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeMasterSend = replies.WaitAsync,
        }, memoryLimit: Limit);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await Handshake.RecordSettledAsync(master);
        await ConnectionProbe.NoneAsync(master);
        var peers = new List<Peer>();

        try
        {
            replies.Hold();
            var holder = await Peer.ConnectAsync(master.ListenUri!);
            peers.Add(holder);
            await holder.SendAsync(handshake.Hello);
            await replies.EnteredAsync(1);

            using var room = HeldInventory.LeaveAbout(master, 64 * 1024, out _);
            var before = master.Budget.Charged;

            for (var index = 0; index < 100; index++)
            {
                peers.Add(await Peer.ConnectAsync(master.ListenUri!));
            }

            for (var index = 0; index < 20; index++)
            {
                var partial = await Peer.ConnectAsync(master.ListenUri!);
                peers.Add(partial);
                await partial.SendAsync(new WireFrame(handshake.Hello.Bytes[..^1]));
            }

            for (var index = 0; index < 30; index++)
            {
                var waiter = await Peer.ConnectAsync(master.ListenUri!);
                peers.Add(waiter);
                await waiter.SendAsync(handshake.Hello);
            }

            await TurnMaster.WaitingAsync(master, 30);
            await Eventually.HoldsAsync(() => ConnectionProbe.Count(master) == 151, "The master did not accept every connection.");
            Assert.Equal(before, master.Budget.Charged);

            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(10, name: 8, data: 16)).AsTask().WaitAsync(Bound);
            Assert.NotNull(master.Set<PieceSchema.Piece>().Get(10L));
        }
        finally
        {
            replies.Dispose();

            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }
}
