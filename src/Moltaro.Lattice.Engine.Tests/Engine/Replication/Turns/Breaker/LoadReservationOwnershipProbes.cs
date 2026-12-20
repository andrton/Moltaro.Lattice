using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;

// Probes of the breaker, target 1: the bytes a load reserves at its turn are handed to several structures, and
// every exit of the connection returns the charge exactly to what it was before the connection came (read
// before, not compared with itself) and leaves no array of the connection reachable.
public sealed class LoadReservationOwnershipProbes
{
    private const long Limit = 8L * InstanceBudget.Segment;

    // A connection whose turn came and whose load waits for memory leaves, by reset or in order.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Leaving_during_the_memory_wait_returns_the_charge_exactly_and_holds_no_array(bool inOrder)
    {
        var allocator = new CountingNativeAllocator();
        var attempts = 0;
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = _ => Interlocked.Increment(ref attempts),
        }, memoryLimit: Limit);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await Handshake.RecordSettledAsync(master);
        await ConnectionProbe.NoneAsync(master);
        var recorded = Volatile.Read(ref attempts);
        using var room = HeldInventory.LeaveAbout(master, 0, out _);
        var before = master.InspectHeld();

        var leaving = await Peer.ConnectAsync(master.ListenUri!);
        await leaving.SendAsync(handshake.Hello);
        await Eventually.HoldsAsync(() => Volatile.Read(ref attempts) == recorded + 1 && master.LoadTurns!.Held == 1,
            "The connection whose turn came did not try to reserve its load.");
        var weak = ConnectionProbe.Weak(master);
        Assert.Equal(before.Charged, master.Budget.Charged);

        if (inOrder)
        {
            leaving.Dispose();
        }
        else
        {
            leaving.Reset();
        }

        await ConnectionProbe.NoneAsync(master);
        var after = master.InspectHeld();
        Assert.Equal(before.Charged, after.Charged);
        Assert.Empty(HeldInventory.Added(after.Arrays, before.Arrays));
        Assert.Equal(0, master.LoadTurns!.Held);
        Assert.Equal(0, master.LoadTurns!.Waiting);
        ConnectionProbe.ExpectCollected(weak);
    }

    // A child is cut in the middle of its load (HeldLink), after its turn reserved and handed out its buffers.
    [Fact]
    public async Task A_child_cut_in_the_middle_of_its_load_returns_the_charge_exactly_and_holds_no_array()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
        }, memoryLimit: Limit);
        await Pieces.InsertBeyondALinkAsync(master);
        var before = HeldInventory.ExpectAtRest(master, allocator);

        await using var failing = TurnChild.Start(master);
        await failing.LoadingAsync();
        var weak = ConnectionProbe.Weak(master);
        Assert.True(master.Budget.Charged > before.Charged, "The loading connection charges nothing.");

        failing.Cut();

        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0 && master.LoadTurns!.Held == 0,
            "The master holds a capture or a turn after the cut.");
        await Eventually.HoldsAsync(() => master.InspectHeld().DeliveryCapacityBytes == before.DeliveryCapacityBytes,
            "The master keeps delivery capacity for the cut child.");
        var after = HeldInventory.ExpectAtRest(master, allocator);
        Assert.Equal(before.Charged, after.Charged);
        Assert.Empty(HeldInventory.Added(after.Arrays, before.Arrays));
        ConnectionProbe.ExpectCollected(weak);
    }

    // The child leaves at the instant its turn is granted: the hook before its reservation resets the peer.
    // "returns" lets the reservation race the watcher of the connection; "waits" holds the reservation until
    // the watcher has ended the connection, so that the bytes are reserved for a connection that has ended.
    // "freed" gets its turn from a holder that ends its load; "join" gets it at once.
    [Theory]
    [InlineData("join", "returns")]
    [InlineData("join", "waits")]
    [InlineData("freed", "returns")]
    [InlineData("freed", "waits")]
    public async Task A_child_that_leaves_at_the_instant_its_turn_is_granted_returns_the_charge_exactly_and_the_next_child_loads(string grant, string reservation)
    {
        var allocator = new CountingNativeAllocator();
        var attempts = 0;
        var resetAt = -1;
        Peer? leaving = null;
        EngineDatabase? self = null;
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = _ =>
            {
                if (Interlocked.Increment(ref attempts) != Volatile.Read(ref resetAt))
                {
                    return;
                }

                Volatile.Read(ref leaving)!.Reset();

                if (reservation == "waits")
                {
                    var deadline = DateTime.UtcNow + Bound;
                    while (!ConnectionProbe.AnyEnded(Volatile.Read(ref self)!) && DateTime.UtcNow < deadline)
                    {
                        Thread.Yield();
                    }

                    Assert.True(ConnectionProbe.AnyEnded(self!), "The watcher did not end the connection of the child that left.");
                }
            },
        }, memoryLimit: Limit);
        Volatile.Write(ref self, master);
        await Pieces.InsertBeyondALinkAsync(master);
        var handshake = await Handshake.RecordSettledAsync(master);
        await ConnectionProbe.NoneAsync(master);
        var before = HeldInventory.ExpectAtRest(master, allocator);
        var recorded = Volatile.Read(ref attempts);

        TurnChild? holder = null;
        try
        {
            if (grant == "freed")
            {
                holder = TurnChild.Start(master);
                await holder.LoadingAsync();
            }

            Volatile.Write(ref resetAt, recorded + (grant == "freed" ? 2 : 1));
            var peer = await Peer.ConnectAsync(master.ListenUri!);
            Volatile.Write(ref leaving, peer);
            await peer.SendAsync(handshake.Hello);

            // The next child starts once the one that leaves has its place: a next child that reached its
            // reservation first would be the one at the instant the hook resets the peer.
            if (grant == "freed")
            {
                await TurnMaster.WaitingAsync(master, 1);
            }
            else
            {
                await Eventually.HoldsAsync(() => Volatile.Read(ref attempts) > recorded, "The child that leaves did not reach its reservation.");
            }

            await using var next = TurnChild.Start(master);

            if (holder is not null)
            {
                await TurnMaster.WaitingAsync(master, grant == "freed" ? 2 : 1);
                await holder.ReleaseAsync();
            }

            await next.ReleaseAsync();
            Pieces.ExpectSameAt(master, next.Child);
            Assert.True(Volatile.Read(ref attempts) >= recorded + (grant == "freed" ? 3 : 2), "The child that left never reached its reservation.");
        }
        finally
        {
            if (holder is not null)
            {
                await holder.DisposeAsync();
            }

            leaving?.Dispose();
        }

        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0 && master.LoadTurns!.Held == 0 && master.LoadTurns!.Waiting == 0,
            "The master holds a capture, a turn or a place after every child has left.");
        await Eventually.HoldsAsync(() => master.InspectHeld().DeliveryCapacityBytes == before.DeliveryCapacityBytes,
            "The master keeps delivery capacity for children that left.");
        var after = HeldInventory.ExpectAtRest(master, allocator);
        Assert.Equal(before.Charged, after.Charged);
        Assert.Empty(HeldInventory.Added(after.Arrays, before.Arrays));
    }

    // The close or the abort of the master at a point of the connection: in the middle of its load, at the
    // instant of its reservation (the hook), and while its load waits for memory. Afterwards every native byte
    // is returned, no array of the connection is reachable, and the port is free.
    [Theory]
    [InlineData("load", "close")]
    [InlineData("load", "abort")]
    [InlineData("reservation", "close")]
    [InlineData("reservation", "abort")]
    [InlineData("memory", "close")]
    [InlineData("memory", "abort")]
    public async Task Close_or_abort_at_each_point_of_a_load_leaves_no_array_of_the_connection_reachable(string point, string end)
    {
        var allocator = new CountingNativeAllocator();
        var faulting = false;
        var attempts = 0;
        var atReservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = _ =>
            {
                Interlocked.Increment(ref attempts);

                if (point == "reservation")
                {
                    atReservation.TrySetResult();
                    goOn.Task.Wait(Bound);
                }
            },
            BeforeRetirement = kind =>
            {
                if (Volatile.Read(ref faulting) && kind is RetiredKindEnum.Root or RetiredKindEnum.DeletedRoot)
                {
                    throw new RetirementInvariantException();
                }
            },
        }, memoryLimit: Limit, listenUri: ReplicationNodes.SeparateLoopback());
        var address = master.ListenUri!;
        var pieces = master.Set<PieceSchema.Piece>();
        await Pieces.InsertBeyondALinkAsync(master);
        TurnChild? child = null;
        IDisposable? room = null;

        try
        {
            if (point == "memory")
            {
                room = HeldInventory.LeaveAbout(master, 0, out _);
            }

            child = TurnChild.Start(master);

            switch (point)
            {
                case "load":
                    await child.LoadingAsync();
                    break;
                case "reservation":
                    await atReservation.Task.WaitAsync(Bound);
                    break;
                default:
                    await Eventually.HoldsAsync(() => Volatile.Read(ref attempts) == 1 && master.LoadTurns!.Held == 1,
                        "The child whose turn came did not try to reserve the memory of its load.");
                    break;
            }

            var weak = ConnectionProbe.Weak(master);

            if (end == "abort")
            {
                Volatile.Write(ref faulting, true);
                await Assert.ThrowsAsync<LatticeException>(() => pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound));
                Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
            }

            var closing = master.CloseAsync().AsTask();
            goOn.TrySetResult();
            await closing.WaitAsync(Bound);
            allocator.ExpectEverythingReturned();
            Assert.Equal(0, master.Budget.Charged);

            room?.Dispose();
            room = null;
            ConnectionProbe.ExpectCollected(weak);

            // The port the close freed is free for every process, and the masters of other suites listen at
            // 127.0.0.1 at ports the system chooses: one may take it while the collections above run. The rival
            // stands for one, unless a real one has taken the port already. The master listens apart from
            // 127.0.0.1 (ReplicationNodes.SeparateLoopback), so neither stands in the way of the second.
            using var rival = new TcpListener(IPAddress.Loopback, address.Port);
            try
            {
                rival.Start();
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
            }

            await using var second = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, address);
            Assert.Equal(address, second.ListenUri);
        }
        finally
        {
            goOn.TrySetResult();
            room?.Dispose();

            if (child is not null)
            {
                await child.DisposeAsync();
            }

            await master.DisposeAsync();
        }
    }

    // The bytes of a load are reserved at the turn with room for exactly them, but a root larger than one piece
    // of the copy buffer (TransferBuffer.PieceSize) needs more while the load runs. The acceptance of the brief:
    // "A capture that cannot reserve its memory within the budget waits in the same way." The child keeps its
    // turn and loads once memory is released. The control leaves 1 MiB more and loads at once.
    [Theory]
    [InlineData(0)]
    [InlineData(1024 * 1024)]
    public async Task A_load_whose_root_needs_more_than_its_reserved_piece_waits_for_memory_instead_of_failing(int extra)
    {
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, memoryLimit: Limit);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await using (await ReplicationNodes.OpenChildAsync(master.ListenUri!))
        {
        }

        var loadBytes = Assert.Single(reservations);
        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The measured child still holds a capture.");
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, name: 8, data: 256 * 1024));

        LoadRoom? room = LoadRoom.Leave(master, loadBytes + extra);
        try
        {
            await using var child = TurnChild.Start(master, openTimeout: ReplicationNodes.BeyondTheBound);
            await Eventually.HoldsAsync(() => reservations.Count == 2, "The child did not come to its turn.");

            // A load that waits keeps its turn and its connection; one that ends frees both. The large root is
            // copied before any frame of the roots is sent, so a load short of memory comes to it at once.
            try
            {
                await Eventually.HoldsAsync(() => master.LoadTurns!.Held == 0 || ConnectionProbe.Count(master) == 0, "kept");
            }
            catch (Exception exception) when (exception.Message == "kept")
            {
            }

            room.Dispose();
            room = null;
            await child.ReleaseAsync();
            Pieces.ExpectSameAt(master, child.Child);
        }
        finally
        {
            room?.Dispose();
        }
    }

    // A load whose copy buffer the budget refuses to grow in its middle, after its turn reserved and handed out
    // its buffers, waits for that memory and ends when the master's OpenTimeout, two seconds here, passes: the
    // charge returns exactly to what it was before the child came, and no array of the connection stays
    // reachable. The weak references are taken at the reservation.
    [Fact]
    public async Task A_load_refused_memory_in_its_middle_returns_the_charge_exactly_and_holds_no_array()
    {
        var allocator = new CountingNativeAllocator();
        var reservations = new ConcurrentQueue<long>();
        EngineDatabase? self = null;
        List<WeakReference>? weak = null;
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = bytes =>
            {
                reservations.Enqueue(bytes);

                if (reservations.Count == 2)
                {
                    Volatile.Write(ref weak, ConnectionProbe.Weak(Volatile.Read(ref self)!));
                }
            },
        }, TimeSpan.FromSeconds(2), memoryLimit: Limit);
        Volatile.Write(ref self, master);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await using (await ReplicationNodes.OpenChildAsync(master.ListenUri!))
        {
        }

        var loadBytes = Assert.Single(reservations);
        await ConnectionProbe.NoneAsync(master);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, name: 8, data: 256 * 1024));
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The measured child still holds a capture.");
        HeldInventory.ExpectAtRest(master, allocator);

        using var room = LoadRoom.Leave(master, loadBytes);
        var before = master.InspectHeld();

        await using var child = TurnChild.Start(master, openTimeout: ReplicationNodes.BeyondTheBound);
        await Assert.ThrowsAsync<LatticeException>(() => child.Opening.WaitAsync(Bound));

        // The load ended in its middle, not at its turn, whose wait for memory the same OpenTimeout also ends:
        // its turn reserved once and was answered, and no LoadEnd came.
        Assert.Equal(2, reservations.Count);
        Assert.True(child.Replied, "The load ended before its turn had reserved its memory.");
        Assert.DoesNotContain(child.FromMaster, frame => frame.Kind == FrameKindEnum.LoadEnd);

        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0 && master.LoadTurns!.Held == 0,
            "The master holds a capture or a turn after the load failed.");
        await Eventually.HoldsAsync(() => master.InspectHeld().DeliveryCapacityBytes == before.DeliveryCapacityBytes,
            "The master keeps delivery capacity for the child whose load failed.");
        var after = master.InspectHeld();
        Assert.Equal(before.Charged, after.Charged);
        Assert.Empty(HeldInventory.Added(after.Arrays, before.Arrays));
        ConnectionProbe.ExpectCollected(Volatile.Read(ref weak)!);
    }
}
