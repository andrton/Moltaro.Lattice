using System.Diagnostics;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// Waits until a master holds nothing for a child any more: no capture in progress
// (EngineCounters.ActiveCaptures is 0), and no child to deliver to, so that a write it publishes retains
// nothing for delivery (EngineCounters.PendingDeliveryBytes is 0;
// docs/design/milestone-1-engine-contract.md, "Replication transport and initial loading": with no child
// and no capture the tail retains nothing). It is what "the child left nothing registered on the master"
// means, since a master never refuses a write because of a child. The master learns that a child has gone
// only when its connection ends, a moment after the child closed, failed or vanished, so the test upserts
// the piece of the id given, or makes the write it gives on a master of another schema, and reads the
// counters about once a millisecond until both are 0, and fails when they are not within the bound. Each
// attempt publishes its write; between two attempts the thread waits outside every lock of the engine.
internal static class NothingRegistered
{
    public static Task ExpectAsync(EngineDatabase master, long id, ControlledTime? delivery = null) =>
        ExpectAsync(master, async () => await master.Set<PieceSchema.Piece>().UpsertAsync(PieceSchema.Of(id, name: 8)), delivery);

    // For a child whose connection failed the master keeps a claim for its SlowPeerTimeout, 30 s by default. A test that
    // gave its master a clock of delivery gives it here too: once the master holds nothing but claims, the clock moves on
    // by that time. It stands still while a child is connected, so it ends no connection.
    public static async Task ExpectAsync(EngineDatabase master, Func<Task> write, ControlledTime? delivery = null)
    {
        var waited = Stopwatch.StartNew();

        while (true)
        {
            await write();

            var counters = master.Counters;

            if (counters.ActiveCaptures == 0 && counters.PendingDeliveryBytes == 0)
            {
                return;
            }

            if (delivery is not null && HoldsOnlyClaims(master))
            {
                delivery.Advance(master.Parts!.Delivery.PeerTimeout);
                delivery.DeliverDueTimers();
            }

            if (waited.Elapsed > Bound)
            {
                Assert.Fail($"Within the bound the master still holds {counters.ActiveCaptures} captures and {counters.PendingDeliveryBytes} bytes for delivery: a child that has gone is still registered on it.");
            }

            await Task.Delay(1);
        }
    }

    private static bool HoldsOnlyClaims(EngineDatabase master)
    {
        var delivery = master.Parts!.Delivery;
        lock (delivery.Writes)
        {
            return delivery.ClaimCount == delivery.CursorCount;
        }
    }
}
