using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// What a child leaves whose connection ends while the master sends to it. Linux tells a process of a reset once, through the
// send or the receive that asks first, and the other one then reads the end of the stream, as from a child that closed.
// Windows tells a send that waits for a child that is behind of a reset, also after the child ended its side in order.
public sealed class EndWhileSendingTests(ITestOutputHelper output)
{
    // Which of the two asks first is a matter of chance: without the rule four resets in five read as an end on Linux.
    private const int Children = 60;

    private const int ClosingChildren = 20;

    // More than the buffers between the two hold while the peer reads nothing (Peer).
    private const int MoreThanTheBuffers = 8 * 1024 * 1024;

    [Fact]
    public async Task A_child_whose_connection_is_reset_while_the_master_sends_to_it_keeps_its_claim()
    {
        // The writer does not pause: the default limit would end the claims of a machine that stands still for a second.
        await using var master = await DeliveryMaster.OpenAsync(limit: 1L << 30, timeout: ReplicationNodes.BeyondTheBound);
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

    // The reset for what the child has not read follows its end in order and can fail the send first. The receiver finds the
    // end then too, on Windows only if it waited for it when the reset came: there the test counts.
    [Fact]
    public async Task A_child_that_is_behind_and_closes_leaves_no_claim()
    {
        await using var master = await OpenMasterAsync();
        await InsertAsync(master, 1);
        var handshake = await Handshake.RecordSettledAsync(master);
        var claims = 0;

        for (var child = 1; child <= ClosingChildren; child++)
        {
            using var peer = await Peer.ConnectAsync(master.ListenUri!);
            await peer.SendAsync(handshake.Hello);
            await peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
            await master.Set<PieceSchema.Piece>().UpsertAsync(PieceSchema.Of(1, MoreThanTheBuffers));
            await peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction);
            await SendWaitsAsync(peer);

            peer.EndInOrder();

            await MasterServesAsync(master, 0);
            claims += await TakeClaimsAsync(master);
        }

        output.WriteLine($"{claims} of {ClosingChildren} children that closed left a claim.");
        Assert.True(claims <= (OperatingSystem.IsWindows() ? ClosingChildren / 4 : 0), $"The master took the close of {claims} of {ClosingChildren} children for a loss.");
    }

    // Nothing more has arrived at the peer at ten looks in a row: its buffer is full, and the send waits.
    private static async Task SendWaitsAsync(Peer peer)
    {
        var (unread, looks) = (0, 0);
        await Eventually.HoldsAsync(() =>
        {
            var now = peer.Unread;
            looks = now == unread ? looks + 1 : 0;
            unread = now;
            return unread > 0 && looks == 10;
        }, "The master went on sending to a peer that reads nothing.");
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
