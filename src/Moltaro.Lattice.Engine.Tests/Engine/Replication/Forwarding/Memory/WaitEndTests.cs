using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A forwarded write that waits on the master for memory, in its resolution while a read holds retired memory or
// as a piece its connection cannot hold, gives back all it holds when the wait ends by the close of the master or
// by the reset of its connection (FrameRelay.Cut). After a reset the master is at rest (HeldInventory.ExpectAtRest)
// and holds no array of the connection; a write already in the resolution goes on once the read has left. After
// a close every piece of native memory the master obtained was returned and no wait is left in its line of memory.
public sealed class WaitEndTests
{
    private const long Waiting = 1_000;

    public static IEnumerable<TheoryDataRow<string, string>> Ends =>
        from wait in new[] { "memory", "piece" }
        from end in new[] { "close", "reset" }
        select new TheoryDataRow<string, string>(wait, end);

    [Theory]
    [MemberData(nameof(Ends))]
    public async Task Close_or_reset_during_a_forwarded_wait_for_memory_returns_the_charge_to_rest(string wait, string end)
    {
        await using var nodes = await ForwardingNodes.OpenAsync(relay: true);
        HeldRead? read = null;
        IDisposable? room = null;

        try
        {
            Task<LatticeWriteResult> writing;
            if (wait == "memory")
            {
                read = await nodes.HoldRetiredMemoryAsync();
                room = nodes.LeaveAtNextRequestFrame(0);
                var waits = RefusedWriteWait.Begins(nodes.Master);
                writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8)).AsTask();
                await RefusedWriteWait.ExpectWaitingAsync(waits, writing);
            }
            else
            {
                room = LoadRoom.Leave(nodes.Master, 0);
                writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8, data: 2 * Protocol.MaxDataPayload)).AsTask();
                await nodes.ExpectPieceAttemptsAsync(writing, 1);
                await nodes.ExpectPieceWaitingAsync(writing);
            }

            if (end == "close")
            {
                var closing = nodes.Master.CloseAsync().AsTask();
                if (read is not null)
                {
                    await read.ReleaseAsync();
                }

                await closing.WaitAsync(Bound);

                // A write in its resolution may still commit once the read has left, before the close ends.
                await Record.ExceptionAsync(() => writing.WaitAsync(Bound));
                Assert.True(writing.IsCompleted, "The forwarded write did not end once its master had closed.");
                room.Dispose();
                nodes.Allocator.ExpectEverythingReturned();
                Assert.False(nodes.Master.Budget.HasWaiter, "A wait was left in the line of memory of the closed master.");
                return;
            }

            nodes.Cut();
            await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            if (read is not null)
            {
                await read.ReleaseAsync();
            }

            await Eventually.HoldsAsync(() => nodes.Master.Counters.QueuedWrites == 0 && nodes.HoldsNoConnection(),
                "The master still holds the write or the connection that was reset.");
            room.Dispose();
            ExpectAtRest(nodes.Master, nodes.Allocator);
        }
        finally
        {
            room?.Dispose();
            read?.Dispose();
        }
    }
}
