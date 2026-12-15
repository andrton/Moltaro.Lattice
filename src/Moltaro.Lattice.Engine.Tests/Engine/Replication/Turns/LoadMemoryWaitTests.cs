using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// A connection whose turn has come reserves the bytes of its load, what a loading connection holds, before
// its HelloReply, and while the budget cannot hold them keeps its turn and waits for released memory (the
// remarks of LatticeDatabaseOptions.ConcurrentChildLoadLimit). A test counts the attempts to reserve
// (EngineTestInputs.BeforeChildLoadReservation) and leaves the room it needs (LoadRoom); the bytes of a load
// are learnt from a child that loads first.
public sealed class LoadMemoryWaitTests
{
    private const long Limit = 8L * InstanceBudget.Segment;

    private static readonly TimeSpan OpenTimeout = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    // The first child is held in the middle of its load, at the send of its roots (HeldMasterSend).
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task The_bytes_of_a_load_are_what_a_loading_connection_holds_and_room_for_exactly_them_loads()
    {
        var allocator = new CountingNativeAllocator();
        var reservations = new ConcurrentQueue<long>();
        using var roots = new HeldMasterSend(FrameKindEnum.Blocks);
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
            BeforeMasterSend = roots.WaitAsync,
        }, memoryLimit: Limit);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var idle = HeldInventory.ExpectAtRest(master, allocator);

        await using var first = TurnChild.Start(master);
        await roots.EnteredAsync();
        var loadBytes = Assert.Single(reservations);
        var loading = HeldInventory.ExpectAtRest(master, allocator);
        Assert.Equal(loadBytes, loading.Charged - idle.Charged);
        roots.Dispose();
        await first.ReleaseAsync();

        using (LoadRoom.Leave(master, loadBytes))
        {
            await using var second = TurnChild.Start(master);
            await second.ReleaseAsync();
            Pieces.ExpectSameAt(master, second.Child);
        }

        Assert.Equal(new[] { loadBytes, loadBytes }, reservations);
    }

    // The clock of delivery of the master moves to one tick before its OpenTimeout: nothing tries again
    // while no memory is released.
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task A_load_one_byte_short_of_memory_keeps_its_turn_without_HelloReply_Waiting_or_capture_and_tries_again_only_once_memory_is_released()
    {
        var time = new ControlledTime();
        var reservations = new ConcurrentQueue<long>();
        await using var master = await OpenAsync(limit: 1, reservations, time);
        await using var measured = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var loadBytes = Assert.Single(reservations);
        var cursors = TurnMaster.Cursors(master);
        using var room = LoadRoom.Leave(master, loadBytes - 1);
        var arms = time.ArmCount;

        await using var waiting = TurnChild.Start(master);
        await Eventually.HoldsAsync(() => reservations.Count == 2 && master.LoadTurns!.Held == 1 && time.ArmCount > arms,
            "The child whose turn came did not try to reserve its load and wait for memory.");

        time.Advance(OpenTimeout - Tick);
        time.DeliverDueTimers();

        Assert.Equal(2, reservations.Count);
        Assert.Empty(waiting.FromMaster);
        Assert.Equal(LatticeDatabaseStateEnum.Connecting, waiting.Child.State);
        Assert.Equal(0, master.Counters.ActiveCaptures);
        Assert.Equal(cursors, TurnMaster.Cursors(master));
        Assert.Equal(1, master.LoadTurns!.Held);
        Assert.Equal(0, master.LoadTurns!.Waiting);

        room.Dispose();
        await waiting.ReleaseAsync();

        Assert.Equal(3, reservations.Count);
        Pieces.ExpectSameAt(master, waiting.Child);
    }

    // The connection short of memory has its turn at once; the next joins the line a second later, so that
    // its own OpenTimeout is not up when the first is ended.
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task A_load_waiting_for_memory_is_reset_at_the_masters_OpenTimeout_and_its_turn_passes_to_the_next()
    {
        var time = new ControlledTime();
        var reservations = new ConcurrentQueue<long>();
        await using var master = await OpenAsync(limit: 1, reservations, time);
        await using var measured = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var loadBytes = Assert.Single(reservations);
        var handshake = await Handshake.RecordSettledAsync(master);
        var recorded = reservations.Count;
        using var room = LoadRoom.Leave(master, loadBytes - 1);
        var arms = time.ArmCount;

        using var expiring = await Peer.ConnectAsync(master.ListenUri!);
        await expiring.SendAsync(handshake.Hello);
        await Eventually.HoldsAsync(() => reservations.Count == recorded + 1 && master.LoadTurns!.Held == 1 && time.ArmCount > arms,
            "The connection whose turn came did not try to reserve its load and wait for memory.");
        time.Advance(TimeSpan.FromSeconds(1));
        arms = time.ArmCount;
        using var next = await Peer.ConnectAsync(master.ListenUri!);
        await next.SendAsync(handshake.Hello);
        await Eventually.HoldsAsync(() => master.LoadTurns!.Waiting == 1 && time.ArmCount > arms,
            "The next connection did not join the line with its wait armed.");

        time.Advance(OpenTimeout - TimeSpan.FromSeconds(1) - Tick);
        time.DeliverDueTimers();
        Assert.Equal(recorded + 1, reservations.Count);
        Assert.Equal(1, master.LoadTurns!.Held);
        Assert.Equal(1, master.LoadTurns!.Waiting);

        time.Advance(Tick);
        time.DeliverDueTimers();

        var (frames, inOrder) = await expiring.ReceiveToTheEndAsync();
        Assert.Empty(frames);
        Assert.False(inOrder, "The master ended the connection waiting for memory in order instead of by reset.");
        await Eventually.HoldsAsync(() => reservations.Count == recorded + 2 && master.LoadTurns!.Waiting == 0 && master.LoadTurns!.Held == 1,
            "The turn of the connection that was ended did not pass to the next.");

        room.Dispose();
        var load = await next.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        Assert.Equal(FrameKindEnum.HelloReply, load[0].Kind);
    }

    // The first child is held at the send of its roots (HeldMasterSend) when the budget is filled, and the
    // second takes the other turn then. What the first lets go of at the end of its load, its frame payload
    // and one piece of its copy buffer, is less than a load, so the second still waits once the first is Ready.
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task A_load_waiting_for_memory_lets_the_load_already_running_go_on_to_Ready()
    {
        var reservations = new ConcurrentQueue<long>();
        using var roots = new HeldMasterSend(FrameKindEnum.Blocks);
        await using var master = await TurnMaster.OpenAsync(limit: 2, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
            BeforeMasterSend = roots.WaitAsync,
        }, OpenTimeout, Limit);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await using var running = TurnChild.Start(master);
        await roots.EnteredAsync();
        using var full = HeldInventory.LeaveAbout(master, 0, out _);

        await using var waiting = TurnChild.Start(master);
        await Eventually.HoldsAsync(() => reservations.Count == 2 && master.LoadTurns!.Held == 2,
            "The second child did not take the other turn and come to the memory of its load.");

        roots.Dispose();
        await running.ReleaseAsync();
        Pieces.ExpectSameAt(master, running.Child);
        await Eventually.HoldsAsync(() => master.LoadTurns!.Held == 1 && master.Counters.ActiveCaptures == 0,
            "The child that loaded did not free its turn.");
        Assert.False(waiting.Replied);
        Assert.Equal(LatticeDatabaseStateEnum.Connecting, waiting.Child.State);

        full.Dispose();
        await waiting.ReleaseAsync();
        Pieces.ExpectSameAt(master, waiting.Child);
    }

    // Both wait for memory, each having come to its first attempt, before room for one load is given.
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task Two_loads_short_of_memory_are_served_oldest_first()
    {
        var reservations = new ConcurrentQueue<long>();
        await using var master = await OpenAsync(limit: 2, reservations, time: null);
        await using var measured = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var loadBytes = Assert.Single(reservations);
        using var room = LoadRoom.Leave(master, loadBytes - 1);

        await using var older = TurnChild.Start(master);
        await Eventually.HoldsAsync(() => reservations.Count == 2 && master.LoadTurns!.Held == 1,
            "The older child did not try to reserve its load.");
        await using var younger = TurnChild.Start(master);
        await Eventually.HoldsAsync(() => reservations.Count == 3 && master.LoadTurns!.Held == 2,
            "The younger child was not given the second turn and did not come to the memory of its load.");

        // Room for one load: the older loads, and the younger still waits.
        room.Give(1);
        await older.ReleaseAsync();
        Assert.False(younger.Replied);
        await Eventually.HoldsAsync(() => master.LoadTurns!.Held == 1, "The older child did not free its turn once it had loaded.");
        Assert.False(younger.Replied);

        room.Dispose();
        await younger.ReleaseAsync();
        Pieces.ExpectSameAt(master, younger.Child);
    }

    private static Task<EngineDatabase> OpenAsync(int limit, ConcurrentQueue<long> reservations, ControlledTime? time) =>
        TurnMaster.OpenAsync(limit, new EngineTestInputs
        {
            DeliveryTime = time,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, OpenTimeout, Limit);
}
