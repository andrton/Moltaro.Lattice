using System.Collections.Concurrent;
using System.Reflection;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Connections;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;

// Probes of the review of the fixes: a load whose copy buffer needs a piece the budget refuses leaves the
// protection of reads, waits in the line of memory for that piece and copies the root again
// (ChildConnection.CopyAsync, LoadTurn.ReserveMoreAsync). The public remarks of ConcurrentChildLoadLimit say
// the loads already running go on while a newer one waits, and that such a load waits as one at its turn.
public sealed class CopyBufferWaitProbes
{
    private const long Limit = 8L * InstanceBudget.Segment;

    // After the pieces of Pieces.InsertBeyondALinkAsync: one root larger than their 1 MiB, by two pieces of
    // the copy buffer, so that a load held in its middle needs more of its buffer only at this root.
    private const long Larger = 25;

    private const int LargerData = 1024 * 1024 + 128 * 1024;

    private static readonly long PieceBytes = MemoryBudget.ArrayBytes<byte>(TransferBuffer.PieceSize);

    // A running load comes to a root that needs two more pieces while a newer load, granted the second turn,
    // waits for the memory of its whole load. Memory for the pieces but not for a whole load is released: the
    // running load goes on and ends, and its buffers are released for the newer one. The control has no newer
    // load: the same release lets the running load end.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_running_load_that_needs_another_piece_goes_on_while_a_newer_load_waits_for_its_whole_memory(bool newerWaits)
    {
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 2, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, memoryLimit: Limit);
        await Pieces.InsertBeyondALinkAsync(master);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Larger, name: 8, data: LargerData));
        var loadBytes = await MeasureLoadAsync(master, reservations);
        var filler = 0L;
        IDisposable? full = null;

        try
        {
            await using var running = TurnChild.Start(master);
            await running.LoadingAsync();

            Assert.True(master.Budget.TryReserveWithinLimit(loadBytes - 1), "No room for the bytes released later.");
            filler = loadBytes - 1;
            full = HeldInventory.LeaveAbout(master, 0, out var left);
            Assert.True(master.Budget.TryReserveWithinLimit(left));
            filler += left;

            await using var newer = newerWaits ? TurnChild.Start(master) : null;
            var line = newerWaits ? 1 : 0;

            if (newerWaits)
            {
                await Eventually.HoldsAsync(() => reservations.Count == 3 && master.LoadTurns!.Held == 2 && MemoryLine(master) == 1,
                    "The newer load did not come to its wait for the memory of its load.");
            }

            var runningReady = running.ReleaseAsync();
            await Eventually.HoldsAsync(() => MemoryLine(master) == line + 1, "The running load did not come to a wait for a piece.");

            master.Budget.Release(loadBytes - 1);
            filler -= loadBytes - 1;

            await runningReady;
            Pieces.ExpectSameAt(master, running.Child);
        }
        finally
        {
            master.Budget.Release(filler);
            full?.Dispose();
        }
    }

    // A newer load leads the line of memory at its turn when a running load comes to a piece and goes ahead of
    // it. The passed load is not lost: once memory is released for both, the running load and then the passed
    // one load.
    [Fact]
    public async Task A_load_passed_at_its_turn_by_a_running_load_still_loads_once_memory_is_released()
    {
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 2, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, memoryLimit: Limit);
        await Pieces.InsertBeyondALinkAsync(master);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Larger, name: 8, data: LargerData));
        await MeasureLoadAsync(master, reservations);
        var filler = 0L;
        IDisposable? full = null;

        try
        {
            await using var running = TurnChild.Start(master);
            await running.LoadingAsync();

            full = HeldInventory.LeaveAbout(master, 0, out var left);
            Assert.True(master.Budget.TryReserveWithinLimit(left));
            filler = left;

            await using var passed = TurnChild.Start(master);
            await Eventually.HoldsAsync(() => reservations.Count == 3 && master.LoadTurns!.Held == 2 && MemoryLine(master) == 1,
                "The newer load did not come to its wait for the memory of its load.");

            var runningReady = running.ReleaseAsync();
            await Eventually.HoldsAsync(() => MemoryLine(master) == 2 && RunningLeader(master) is not null,
                "The running load did not go ahead of the newer load in the line of memory.");

            master.Budget.Release(filler);
            filler = 0;
            full.Dispose();
            full = null;

            await runningReady;
            await passed.ReleaseAsync();
            Pieces.ExpectSameAt(master, running.Child);
            Pieces.ExpectSameAt(master, passed.Child);
        }
        finally
        {
            master.Budget.Release(filler);
            full?.Dispose();
        }
    }

    // The child leaves while its load waits for a piece. As a holder that leaves while it waits for the memory
    // of its load at its turn, it gives up its turn, its capture and its connection then, not at the master's
    // OpenTimeout, which lies beyond the bound.
    [Fact]
    public async Task A_child_that_leaves_while_its_load_waits_for_a_piece_frees_its_turn_and_capture_before_the_masters_OpenTimeout()
    {
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
        }, memoryLimit: Limit);
        await Pieces.InsertBeyondALinkAsync(master);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Larger, name: 8, data: LargerData));
        var filler = 0L;
        IDisposable? full = null;
        Task? opening = null;

        try
        {
            await using var leaving = TurnChild.Start(master);
            await leaving.LoadingAsync();

            full = HeldInventory.LeaveAbout(master, 0, out var left);
            Assert.True(master.Budget.TryReserveWithinLimit(left));
            filler = left;

            opening = leaving.ReleaseAsync();
            await Eventually.HoldsAsync(() => MemoryLine(master) == 1 && master.LoadTurns!.Held == 1,
                "The load did not come to a wait for a piece.");

            leaving.Cut();

            await Eventually.HoldsAsync(
                () => master.LoadTurns!.Held == 0 && master.Counters.ActiveCaptures == 0 && ConnectionProbe.Count(master) == 0,
                "The master keeps the turn, the capture or the connection of a child that left while its load waited for a piece.");
        }
        finally
        {
            master.Budget.Release(filler);
            full?.Dispose();

            if (opening is not null)
            {
                await Assert.ThrowsAnyAsync<Exception>(() => opening);
            }
        }
    }

    // The load waits four times for a piece, the last time for the piece and a larger list of the pieces
    // (TransferBuffer.NextPieceBytes), then loads. Once its child has left, the charge is what it was at rest
    // before the child came, read before, and no array of the connection is held.
    [Fact]
    public async Task A_load_that_waited_for_several_pieces_returns_the_charge_exactly_when_its_child_leaves()
    {
        var allocator = new CountingNativeAllocator();
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, memoryLimit: Limit);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, name: 8, data: 256 * 1024));
        var loadBytes = await MeasureLoadAsync(master, reservations);
        var before = HeldInventory.ExpectAtRest(master, allocator);

        var steps = new[] { PieceBytes, PieceBytes, PieceBytes, PieceBytes + MemoryBudget.ArrayBytes<TransferPiece>(8) };
        var held = steps.Sum() + 8 * PieceBytes;
        Assert.True(master.Budget.TryReserveWithinLimit(held), "No room for the bytes released later.");
        LoadRoom? room = LoadRoom.Leave(master, loadBytes);

        try
        {
            await using (var child = TurnChild.Start(master))
            {
                await Eventually.HoldsAsync(() => reservations.Count == 2 && MemoryLine(master) == 1 && Free(master) == 0,
                    "The load did not come to a wait for a piece.");

                foreach (var step in steps[..^1])
                {
                    master.Budget.Release(step);
                    held -= step;
                    await Eventually.HoldsAsync(() => Free(master) == 0, "The load did not take the piece released for it.");
                    Assert.Equal(1, master.LoadTurns!.Held);
                }

                // The last piece grows the list: the smaller list is released, and the load ends or waits again.
                master.Budget.Release(steps[^1]);
                held -= steps[^1];
                await Eventually.HoldsAsync(() => master.LoadTurns!.Held == 0 || (MemoryLine(master) == 1 && Free(master) < PieceBytes),
                    "The load did not take the piece and the list released for it.");

                master.Budget.Release(held);
                held = 0;
                room.Dispose();
                room = null;

                await child.ReleaseAsync();
                Pieces.ExpectSameAt(master, child.Child);
            }

            await ConnectionProbe.NoneAsync(master);
            await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0 && master.LoadTurns!.Held == 0,
                "The master holds a capture or a turn after the child left.");
            await Eventually.HoldsAsync(() => master.InspectHeld().DeliveryCapacityBytes == before.DeliveryCapacityBytes,
                "The master keeps delivery capacity for the child that left.");
            var after = HeldInventory.ExpectAtRest(master, allocator);
            Assert.Equal(before.Charged, after.Charged);
            Assert.Empty(HeldInventory.Added(after.Arrays, before.Arrays));
        }
        finally
        {
            master.Budget.Release(held);
            room?.Dispose();
        }
    }

    // The master closes while a load waits for a piece: the close completes within the bound although
    // SlowPeerTimeout and OpenTimeout lie beyond it, every native byte is returned and nothing is charged.
    [Fact]
    public async Task A_close_while_a_load_waits_for_a_piece_completes_without_the_grace_and_leaves_nothing()
    {
        var allocator = new CountingNativeAllocator();
        var reservations = new ConcurrentQueue<long>();
        var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, memoryLimit: Limit);
        TurnChild? child = null;
        LoadRoom? room = null;

        try
        {
            await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, name: 8, data: 256 * 1024));
            var loadBytes = await MeasureLoadAsync(master, reservations);
            room = LoadRoom.Leave(master, loadBytes);

            child = TurnChild.Start(master);
            await Eventually.HoldsAsync(() => reservations.Count == 2 && MemoryLine(master) == 1 && Free(master) == 0,
                "The load did not come to a wait for a piece.");
            var weak = ConnectionProbe.Weak(master);

            await master.CloseAsync().AsTask().WaitAsync(Bound);
            allocator.ExpectEverythingReturned();
            Assert.Equal(0, master.Budget.Charged);

            room.Dispose();
            room = null;
            ConnectionProbe.ExpectCollected(weak);
            await Assert.ThrowsAsync<LatticeException>(() => child.Opening.WaitAsync(Bound));
        }
        finally
        {
            room?.Dispose();

            if (child is not null)
            {
                await child.DisposeAsync();
            }

            await master.DisposeAsync();
        }
    }

    // From its Hello to LoadEnd a child sends nothing, so no byte comes between the two aborts. Each wait watches the child by a
    // receive of its own, and each of these may be aborted once (docs/design/milestone-1-engine-contract.md, "Waiting").
    [Fact]
    public async Task A_load_that_is_aborted_once_in_each_of_two_waits_for_memory_goes_on()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        var aborted = 0;
        using var aborts = new AtTheAbort(() => Interlocked.Increment(ref aborted));
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,

            // The loop that accepts a connection begins it right after this.
            DescriptorNumber = accepted =>
            {
                aborts.Follow();

                return accepted.Handle;
            },
        }, memoryLimit: Limit);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, name: 8, data: 256 * 1024));
        var loadBytes = await MeasureLoadAsync(master, reservations);
        var held = PieceBytes;
        Assert.True(master.Budget.TryReserveWithinLimit(held), "No room for the piece released later.");
        LoadRoom? room = LoadRoom.Leave(master, loadBytes);

        try
        {
            await using var child = TurnChild.Start(master);
            await Eventually.HoldsAsync(() => reservations.Count == 2 && Free(master) == 0 && RunningLeader(master) is not null,
                "The load did not come to its first wait for a piece.");
            var first = RunningLeader(master);
            var connection = Assert.Single(ConnectionProbe.Connections(master));
            await AbortAsync();

            master.Budget.Release(held);
            held = 0;
            await Eventually.HoldsAsync(() => !IsKept() || (RunningLeader(master) is { } second && second != first),
                "The load did not come to its second wait for a piece.");
            Assert.True(IsKept(), "The abort in the first wait ended the connection.");
            await AbortAsync();

            room.Dispose();
            room = null;
            var ready = child.ReleaseAsync();
            await Eventually.HoldsAsync(() => ready.IsCompleted || !IsKept(), "The load did not end.");
            Assert.True(IsKept(), "The abort in the second wait ended the connection.");
            await ready;
            Pieces.ExpectSameAt(master, child.Child);

            bool IsKept() => ConnectionProbe.Connections(master).Contains(connection);

            // Memory that comes before the receive has thrown would end it as cancelled.
            async Task AbortAsync()
            {
                var before = Volatile.Read(ref aborted);
                await SystemAbort.OnceAsync(ConnectionProbe.SocketOf(ConnectionProbe.Frames(connection)));
                await Eventually.HoldsAsync(() => Volatile.Read(ref aborted) > before, "The receive did not end with the abort.");
            }
        }
        finally
        {
            master.Budget.Release(held);
            room?.Dispose();
        }
    }

    // While the load waits for a piece of the copy of a large root, that root is replaced by a small one. The
    // load copies the root again once memory is released and the child holds what the master holds, each
    // piece one whole written state.
    [Fact]
    public async Task A_root_replaced_while_its_copy_waits_for_a_piece_reaches_the_child_whole()
    {
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, memoryLimit: Limit);
        var pieces = master.Set<PieceSchema.Piece>();
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await pieces.InsertAsync(Pieces.Versioned(3, version: 1, dataBytes: 256 * 1024));
        var loadBytes = await MeasureLoadAsync(master, reservations);

        const long ForTheWrite = 32 * 1024;
        var held = ForTheWrite;
        Assert.True(master.Budget.TryReserveWithinLimit(held), "No room for the bytes released later.");
        LoadRoom? room = LoadRoom.Leave(master, loadBytes);

        try
        {
            await using var child = TurnChild.Start(master);
            await Eventually.HoldsAsync(() => reservations.Count == 2 && MemoryLine(master) == 1 && Free(master) == 0,
                "The load did not come to a wait for a piece.");

            // Too little for a piece: the load tries, is refused and waits again; the write fits.
            master.Budget.Release(ForTheWrite);
            held = 0;
            await pieces.UpsertAsync(Pieces.Versioned(3, version: 2, dataBytes: 16)).AsTask().WaitAsync(Bound);
            Assert.Equal(1, master.LoadTurns!.Held);

            room.Dispose();
            room = null;
            await child.ReleaseAsync();

            Pieces.ExpectSameAt(master, child.Child);
            Assert.All(child.Child.Set<PieceSchema.Piece>().Enumerate().Where(piece => piece.Id == 3), piece => Assert.True(Pieces.IsWhole(piece)));
        }
        finally
        {
            master.Budget.Release(held);
            room?.Dispose();
        }
    }

    // The bytes a load reserves at its turn, measured by a child that loads at once, and the master at rest
    // after it.
    private static async Task<long> MeasureLoadAsync(EngineDatabase master, ConcurrentQueue<long> reservations)
    {
        await using (await ReplicationNodes.OpenChildAsync(master.ListenUri!))
        {
        }

        var loadBytes = Assert.Single(reservations);
        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The measured child still holds a capture.");
        return loadBytes;
    }

    private static long Free(EngineDatabase master) => master.Counters.MemoryLimit - master.Budget.Charged;

    // The loads in the line of memory (LoadTurns), read under its lock.
    private static int MemoryLine(EngineDatabase master)
    {
        var turns = master.LoadTurns!;

        lock (turns.Gate)
        {
            return Line(turns).Count;
        }
    }

    // The place at the head of the line of memory when a running load waits there for a piece, one of its own for each wait.
    private static LinkedListNode<LoadTurn>? RunningLeader(EngineDatabase master)
    {
        var turns = master.LoadTurns!;

        lock (turns.Gate)
        {
            return Line(turns).First is { Value.Running: true } leader ? leader : null;
        }
    }

    private static LinkedList<LoadTurn> Line(LoadTurns turns) =>
        (LinkedList<LoadTurn>)typeof(LoadTurns).GetField("_memoryLine", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(turns)!;
}
