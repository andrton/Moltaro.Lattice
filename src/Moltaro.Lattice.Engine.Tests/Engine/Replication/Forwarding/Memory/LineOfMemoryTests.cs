using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A piece of a forwarded request waits in the line of memory of the master behind the loads already running
// and ahead of the loads still waiting for the memory of their turn (docs/design/storage-and-maintenance.md,
// "The memory budget"). The memory of the master is held by an array that leaves no room and by bytes the test
// reserves and gives back, so that a release is exactly the room it names.
public sealed class LineOfMemoryTests
{
    private const long Waiting = 1_000;

    // After the pieces of Pieces.InsertBeyondALinkAsync: one root larger than their 1 MiB by two pieces of the
    // copy buffer, so that a load held in its middle needs more of its buffer only at this root.
    private const long Larger = 25;

    private const int LargerData = 1024 * 1024 + 128 * 1024;

    private static readonly long PieceBytes = MemoryBudget.ArrayBytes<byte>(TransferBuffer.PieceSize);

    // A newer child waits for the memory of its load when the piece joins the line. The room then released holds
    // the piece and its write but not that load.
    [Fact]
    public async Task A_waiting_piece_goes_ahead_of_a_load_waiting_for_the_memory_of_its_turn()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        var master = nodes.Master;
        var measured = Assert.Single(nodes.LoadReservations);

        // The first stored piece makes the first page of the root table, which the room released later does not
        // hold, and nothing retired is left to be freed into that room.
        await nodes.StoreAsync(1);
        master.DrainRetired();
        var filler = 0L;
        IDisposable? full = null;

        try
        {
            Assert.True(master.Budget.TryReserveWithinLimit(measured - 1), "No room for the bytes released later.");
            filler = measured - 1;
            full = LeaveAbout(master, 0, out var left);
            Assert.True(master.Budget.TryReserveWithinLimit(left));
            filler += left;

            await using var newer = TurnChild.Start(master, new EngineTestInputs { Time = new StillTime() });
            await Eventually.HoldsAsync(() => nodes.Loads == 2 && master.Budget.HasWaiter,
                "The newer child did not come to its wait for the memory of its load.");
            var loadBytes = nodes.LoadReservations.Last();

            var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(writing, 1);
            var room = Assert.Single(nodes.PieceAttempts) + UnitEstimate(1) + 1024;
            Assert.True(room < loadBytes && room <= filler, $"The room for the piece and its write, {room} bytes, would hold the load of {loadBytes} bytes.");

            master.Budget.Release(room);
            filler -= room;

            Assert.True((await writing.WaitAsync(Bound)).Changed);
            Assert.False(newer.Replied);

            master.Budget.Release(filler);
            filler = 0;
            full.Dispose();
            full = null;
            await newer.ReleaseAsync();
        }
        finally
        {
            master.Budget.Release(filler);
            full?.Dispose();
        }

        Assert.Equal(Waiting, master.Set<PieceSchema.Piece>().Get(Waiting)?.Id);
    }

    // A running load comes to the larger root, which needs two more pieces of its copy buffer, while the memory
    // is full, and the piece of a forwarded request joins the line after it. Room for one piece of the copy
    // buffer is released: the running load takes it and waits for the next, and the forwarded piece still waits.
    [Fact]
    public async Task A_waiting_piece_stays_behind_a_running_load_that_waits_for_a_piece_of_its_copy_buffer()
    {
        await using var nodes = await ForwardingNodes.OpenAsync(limit: 8L * Segment);
        var master = nodes.Master;

        // The forwarding child follows each piece: one that lags beyond what the tail of the master holds is
        // revoked, which is not under test here.
        await Pieces.InsertBeyondALinkAsync(master, nodes.Child);
        var larger = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Larger, name: 8, data: LargerData));
        await nodes.Child.WaitForPositionAsync(larger.Position, Bound);

        // Nothing retired is left to be freed into the room released for the running load. Drained before the load
        // begins: until a drain moves the epoch on, a copy of the load reads under the epoch of what the inserts
        // retired, and a drain while a copy reads leaves that retired (RetiredMemory).
        master.DrainRetired();
        var filler = 0L;
        IDisposable? full = null;

        try
        {
            await using var running = TurnChild.Start(master, new EngineTestInputs { Time = new StillTime() });
            await running.LoadingAsync();

            Assert.True(master.Budget.TryReserveWithinLimit(PieceBytes), "No room for the piece released later.");
            filler = PieceBytes;
            full = LeaveAbout(master, 0, out var left);
            Assert.True(master.Budget.TryReserveWithinLimit(left));
            filler += left;

            var runningReady = running.ReleaseAsync();
            await Eventually.HoldsAsync(() => master.Budget.HasWaiter, "The running load did not come to a wait for a piece.");

            var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(writing, 1);

            master.Budget.Release(PieceBytes);
            filler -= PieceBytes;

            await Eventually.HoldsAsync(() => Free(master) == 0, "The running load did not take the piece released for it.");
            Assert.False(writing.IsCompleted, "The forwarded piece went ahead of the running load.");
            Assert.Null(master.Set<PieceSchema.Piece>().Get(Waiting));

            master.Budget.Release(filler);
            filler = 0;
            full.Dispose();
            full = null;

            await runningReady;
            Assert.True((await writing.WaitAsync(Bound)).Changed);
        }
        finally
        {
            master.Budget.Release(filler);
            full?.Dispose();
        }
    }

    // A newer child waits for the memory of its load behind a first piece. Once that piece has its room, the load
    // leads and is held after it read its lead, before its attempt; a second piece joins ahead of it and attempts.
    // The load, let go, makes no attempt of its own: a free that holds the second piece, though not the load, wakes
    // that piece. The master's clock of delivery tells when the load waits again (LoadTurn.WaitAtMostAsync).
    [Fact]
    public async Task A_load_held_after_it_read_its_lead_leaves_the_wake_of_a_free_to_the_piece_that_joined_ahead()
    {
        var delivery = new ControlledTime();
        await using var nodes = await ForwardingNodes.OpenAsync(delivery: delivery);
        var master = nodes.Master;
        var measured = Assert.Single(nodes.LoadReservations);

        await nodes.StoreAsync(1);
        master.DrainRetired();
        var filler = 0L;
        IDisposable? full = null;
        IDisposable? refilled = null;
        using var held = new HeldEngineCallback();

        try
        {
            Assert.True(master.Budget.TryReserveWithinLimit(measured - 1), "No room for the bytes released later.");
            filler = measured - 1;
            full = LeaveAbout(master, 0, out var left);
            Assert.True(master.Budget.TryReserveWithinLimit(left));
            filler += left;

            await using var newer = TurnChild.Start(master, new EngineTestInputs { Time = new StillTime() });
            await Eventually.HoldsAsync(() => nodes.Loads == 2 && master.Budget.HasWaiter,
                "The newer child did not come to its wait for the memory of its load.");
            var loadBytes = nodes.LoadReservations.Last();
            nodes.AtNextLoadReservation(held.Hold);

            var first = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(first, 1);
            var room = Assert.Single(nodes.PieceAttempts) + UnitEstimate(1) + 1024;
            Assert.True(room < loadBytes && 2 * room <= filler, $"The room for a piece and its write, {room} bytes, would hold the load of {loadBytes} bytes.");

            master.Budget.Release(room);
            filler -= room;
            await held.ReachedAsync();
            var committed = await first.WaitAsync(Bound);
            await nodes.Child.WaitForPositionAsync(committed.Position, Bound);
            master.DrainRetired();
            refilled = LeaveAbout(master, 0, out left);
            Assert.True(master.Budget.TryReserveWithinLimit(left));
            filler += left;

            // The premise: the first piece left the line, and the held load has made no attempt since.
            Assert.False(master.Budget.HasWaiter);

            // The first piece made one or two attempts, as its room came before or after its first.
            var attempts = nodes.PieceAttempts.Count;
            var second = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting + 1, 8)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(second, attempts + 1);
            await Eventually.HoldsAsync(() => master.Budget.HasWaiter, "The second piece made no attempt.");

            var arms = delivery.ArmCount;
            held.Release();
            await Eventually.HoldsAsync(() => delivery.ArmCount > arms, "The load did not wait again.");

            master.Budget.Release(room);
            filler -= room;

            Assert.True((await second.WaitAsync(Bound)).Changed);
            Assert.False(newer.Replied);

            master.Budget.Release(filler);
            filler = 0;
            full.Dispose();
            full = null;
            refilled.Dispose();
            refilled = null;
            await newer.ReleaseAsync();
        }
        finally
        {
            master.Budget.Release(filler);
            full?.Dispose();
            refilled?.Dispose();
        }
    }

    private static long Free(EngineDatabase master) => master.Counters.MemoryLimit - master.Budget.Charged;
}
