using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;

// Probes of the breaker, target 6: a connection paused on a piece ends when its child departs, when the
// connection is reset, or when the master closes (the brief, step 2, test 11: "Close or reset during ... a piece
// wait returns the charge to rest"; milestone-1-engine-contract.md, "Close or an observed connection end releases
// that connection's cursor"). No clock moves: neither the deadline of the piece nor a heartbeat of the master ends
// the wait. The connection ends within Prompt, and the room released afterwards wakes no attempt of it.
public sealed class PausedConnectionEndProbes
{
    // Far beyond what the end of a connection on loopback takes, far below the bound of the tests.
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);

    // A third of the MasterSilenceTimeout of the child (BreakerNodes).
    private static readonly TimeSpan Heartbeat = TimeSpan.FromDays(1) / 3;

    [Theory]
    [InlineData("depart")]
    [InlineData("reset")]
    [InlineData("close")]
    public async Task A_connection_paused_on_a_piece_ends_promptly_when_its_child_departs_its_connection_resets_or_the_master_closes(string end)
    {
        await using var nodes = await BreakerNodes.OpenAsync(relay: end == "reset");
        var master = nodes.Master;
        var position = master.Position;
        Task<LatticeWriteResult> writing;
        bool ended;
        int heartbeats = 0;
        int attempts;

        using (LoadRoom.Leave(master, 0))
        {
            writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            await Eventually.HoldsAsync(() => writing.IsCompleted || (nodes.PieceAttempts.Count == 1 && master.Budget.HasWaiter),
                "The piece of the request did not come to wait in the line of memory.");
            Assert.False(writing.IsCompleted, "The write ended instead of waiting for the memory of its piece.");

            Task closing = Task.CompletedTask;
            switch (end)
            {
                case "depart":
                    await nodes.Child.DisposeAsync().AsTask().WaitAsync(Bound);
                    break;

                case "reset":
                    nodes.Cut();
                    break;

                default:
                    closing = master.CloseAsync().AsTask();
                    break;
            }

            ended = await WithinAsync(() => closing.IsCompleted && (end == "close" || (nodes.HoldsNoConnection() && !master.Budget.HasWaiter)));

            // What ends it otherwise: the heartbeats of the master, each a third of the child's MasterSilenceTimeout.
            heartbeats = 0;
            while (!ended && heartbeats < 2)
            {
                heartbeats++;
                nodes.Silence.Advance(Heartbeat);
                nodes.Silence.DeliverDueTimers();
                ended = await WithinAsync(() => nodes.HoldsNoConnection() && !master.Budget.HasWaiter);
            }

            attempts = nodes.PieceAttempts.Count;
        }

        await Record.ExceptionAsync(() => writing.WaitAsync(Bound));

        Assert.True(heartbeats == 0, $"The master still held the connection paused on a piece {Prompt} after the {end}, with no clock moved; it ended: {ended}, at heartbeat {heartbeats} of the master.");
        Assert.Equal(attempts, nodes.PieceAttempts.Count);
        if (end == "close")
        {
            nodes.Allocator.ExpectEverythingReturned();
            return;
        }

        Assert.Equal(position, master.Position);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
        master.ResetBudgetPeak();
        ExpectAtRest(master, nodes.Allocator);
    }

    private static async Task<bool> WithinAsync(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();

        while (!condition())
        {
            if (waited.Elapsed > Prompt)
            {
                return false;
            }

            await Task.Delay(1);
        }

        return true;
    }
}
