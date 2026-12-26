using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// Linux tells a process of a reset once, through the send or the receive that asks first, and the other one then reads the
// end of the stream, as from a peer that ended its side in order. A master sends to a child and receives from it at once.
public sealed class ResetWhileSendingTests
{
    // Which of the two asks first is a matter of chance: without the rule about one reset in two reads as an end on Linux.
    private const int Children = 60;

    [Fact]
    public async Task A_child_whose_connection_is_reset_while_the_master_sends_to_it_keeps_its_claim()
    {
        await using var master = await OpenMasterAsync();
        await InsertAsync(master, 1);
        var handshake = await Handshake.RecordSettledAsync(master);
        using var stop = new CancellationTokenSource();
        var writing = Task.Run(() => WriteAsync(master, stop.Token));

        for (var child = 1; child <= Children; child++)
        {
            using var peer = await Peer.ConnectAsync(master.ListenUri!);
            await peer.SendAsync(handshake.Hello);
            await peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction);

            peer.Reset();

            await MasterServesAsync(master, 0);
            Assert.True(await TakeClaimsAsync(master) == 1, $"The master took the reset of child {child} for its close.");
        }

        await stop.CancelAsync();
        await writing.WaitAsync(Bound);
    }

    private static async Task WriteAsync(EngineDatabase master, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await master.Set<PieceSchema.Piece>().UpsertAsync(PieceSchema.Of(1, 8), CancellationToken.None);
        }
    }

    // How many claims the master holds, which it lets go, so that they do not hold all that is written.
    private static async Task<int> TakeClaimsAsync(EngineDatabase master)
    {
        var claims = 0;
        await Eventually.HoldsAsync(() => master.TryRunMaintenanceStep(parts =>
        {
            claims = parts.Delivery.ClaimCount;
            parts.Delivery.DropClaims();
        }), "The writes left no moment to count the claims.");
        return claims;
    }
}
