using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;

// Probes of the breaker, target 4: the wait of a load for memory. It is woken by released memory only, serves
// the oldest first, ends at the master's OpenTimeout and not before it (the brief, step 1, tests 5 and 7: "one
// tick before still waiting; at it ended"), and a close while it is woken completes without the grace.
public sealed class MemoryWaitProbes
{
    private const long Limit = 8L * InstanceBudget.Segment;

    private static readonly TimeSpan OpenTimeout = TimeSpan.FromMinutes(10);

    // Three loads wait for memory; room for one load at a time is released, and each time the oldest of those
    // still waiting is the one that loads.
    [Fact]
    public async Task Three_loads_short_of_memory_load_oldest_first_one_release_at_a_time()
    {
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 3, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, OpenTimeout, Limit);
        await using (await ReplicationNodes.OpenChildAsync(master.ListenUri!))
        {
        }

        var loadBytes = Assert.Single(reservations);
        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The measured child still holds a capture.");
        Assert.True(master.Budget.TryReserveWithinLimit(3 * loadBytes), "No room for the filler.");
        using var full = HeldInventory.LeaveAbout(master, 0, out var left);
        Assert.True(master.Budget.TryReserveWithinLimit(left));
        var filler = 3 * loadBytes + left;

        try
        {
            await using var first = TurnChild.Start(master);
            await Eventually.HoldsAsync(() => reservations.Count == 2, "The first did not come to its reservation.");
            await using var second = TurnChild.Start(master);
            await Eventually.HoldsAsync(() => reservations.Count == 3, "The second did not come to its reservation.");
            await using var third = TurnChild.Start(master);
            await Eventually.HoldsAsync(() => reservations.Count == 4 && master.LoadTurns!.Held == 3, "The third did not come to its reservation.");

            var children = new[] { first, second, third };

            for (var index = 0; index < children.Length; index++)
            {
                master.Budget.Release(loadBytes);
                filler -= loadBytes;
                await children[index].ReleaseAsync();

                for (var later = index + 1; later < children.Length; later++)
                {
                    Assert.False(children[later].Replied, $"Child {later + 1} loaded before child {index + 1} had been served alone.");
                }
            }
        }
        finally
        {
            master.Budget.Release(filler);
        }
    }

    // The load waits for memory from t0. Half a millisecond later (a whole one in the control) a release too small
    // for it does not wake it: it makes no attempt and goes on waiting. One tick before t0 + OpenTimeout it still
    // waits; at it the load ends, and it never tried again.
    [Theory]
    [InlineData(5_000)]
    [InlineData(10_000)]
    public async Task A_load_not_woken_by_a_release_too_small_still_waits_one_tick_before_the_masters_OpenTimeout(long ticks)
    {
        var time = new ControlledTime();
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DeliveryTime = time,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, OpenTimeout, Limit);
        await using (await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() }))
        {
        }

        var loadBytes = Assert.Single(reservations);
        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The measured child still holds a capture.");
        var handshake = await Handshake.RecordSettledAsync(master);
        await ConnectionProbe.NoneAsync(master);
        var recorded = reservations.Count;
        using var room = LoadRoom.Leave(master, loadBytes - 2);

        using var waiting = await Peer.ConnectAsync(master.ListenUri!);
        await waiting.SendAsync(handshake.Hello);
        await Eventually.HoldsAsync(() => reservations.Count == recorded + 1 && master.LoadTurns!.Held == 1 && time.HasTimerDueIn(OpenTimeout),
            "The connection did not come to its memory wait.");

        time.Advance(TimeSpan.FromTicks(ticks));
        room.Give(1);

        // The only timer of the clock of delivery is that of the memory wait: no connection has sent a frame and
        // no capture is registered.
        time.Advance(OpenTimeout - TimeSpan.FromTicks(ticks) - Tick);
        var delivered = time.DeliverDueTimers();
        var endedEarly = false;

        if (delivered > 0)
        {
            var (_, ended) = await waiting.ReceiveUntilOrTheEndAsync(_ => false);
            endedEarly = ended;
        }

        Assert.True(delivered == 0, $"A timer fired one tick before the OpenTimeout of the load; the connection ended then: {endedEarly}.");
        Assert.Equal(1, master.LoadTurns!.Held);

        time.Advance(Tick);
        time.DeliverDueTimers();
        var (frames, inOrder) = await waiting.ReceiveToTheEndAsync();
        Assert.Empty(frames);
        Assert.False(inOrder);

        // The load ends only after any attempt a wake would have made, so an attempt would be counted by now.
        Assert.True(reservations.Count == recorded + 1, "The release too small woke the load to try again.");
    }

    // The load waits for memory from t0. A second later a release lets it fit and wakes it; before its attempt
    // the room is taken back (BeforeChildLoadReservation), so the attempt fails and the load waits on for what is
    // left of its OpenTimeout. One tick before t0 + OpenTimeout it still waits; at it the load ends, after two
    // attempts.
    [Fact]
    public async Task A_load_woken_by_a_release_that_fits_whose_room_is_taken_back_before_its_attempt_still_waits_one_tick_before_the_masters_OpenTimeout_and_ends_at_it()
    {
        var time = new ControlledTime();
        var reservations = new ConcurrentQueue<long>();
        Action? beforeAttempt = null;
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DeliveryTime = time,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = bytes =>
            {
                reservations.Enqueue(bytes);
                Interlocked.Exchange(ref beforeAttempt, null)?.Invoke();
            },
        }, OpenTimeout, Limit);
        await using (await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() }))
        {
        }

        var loadBytes = Assert.Single(reservations);
        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The measured child still holds a capture.");
        var handshake = await Handshake.RecordSettledAsync(master);
        await ConnectionProbe.NoneAsync(master);
        var recorded = reservations.Count;
        using var room = LoadRoom.Leave(master, loadBytes - 2);
        var takenBack = false;

        try
        {
            using var waiting = await Peer.ConnectAsync(master.ListenUri!);
            await waiting.SendAsync(handshake.Hello);
            await Eventually.HoldsAsync(() => reservations.Count == recorded + 1 && master.LoadTurns!.Held == 1 && time.HasTimerDueIn(OpenTimeout),
                "The connection did not come to its memory wait.");
            var armed = time.ArmCount;

            Volatile.Write(ref beforeAttempt, () => takenBack = master.Budget.TryReserveWithinLimit(2));
            time.Advance(TimeSpan.FromSeconds(1));
            room.Give(2);
            await Eventually.HoldsAsync(() => reservations.Count == recorded + 2 && time.ArmCount > armed,
                "The release that fits did not wake the load, or the load did not wait again after its attempt.");
            Assert.True(takenBack, "The room was not taken back before the attempt.");

            // The only timer of the clock of delivery is that of the memory wait.
            time.Advance(OpenTimeout - TimeSpan.FromSeconds(1) - Tick);
            Assert.Equal(0, time.DeliverDueTimers());
            Assert.Equal(1, master.LoadTurns!.Held);

            time.Advance(Tick);
            time.DeliverDueTimers();
            var (frames, inOrder) = await waiting.ReceiveToTheEndAsync();
            Assert.Empty(frames);
            Assert.False(inOrder);
            Assert.Equal(recorded + 2, reservations.Count);
        }
        finally
        {
            if (takenBack)
            {
                master.Budget.Release(2);
            }
        }
    }

    // The memory is released at the instant the OpenTimeout of the load is up, before the master has delivered
    // its timer, as a turn freed at the instant a waiter expires is not given to it (MasterTurnTimeoutTests).
    [Fact]
    public async Task Memory_released_at_the_instant_the_load_expires_is_not_given_to_it()
    {
        var time = new ControlledTime();
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DeliveryTime = time,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, OpenTimeout, Limit);
        await using (await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() }))
        {
        }

        var loadBytes = Assert.Single(reservations);
        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The measured child still holds a capture.");
        var handshake = await Handshake.RecordSettledAsync(master);
        await ConnectionProbe.NoneAsync(master);
        var recorded = reservations.Count;
        var room = LoadRoom.Leave(master, loadBytes - 1);

        try
        {
            using var expiring = await Peer.ConnectAsync(master.ListenUri!);
            await expiring.SendAsync(handshake.Hello);
            await Eventually.HoldsAsync(() => reservations.Count == recorded + 1 && master.LoadTurns!.Held == 1 && time.HasTimerDueIn(OpenTimeout),
                "The connection did not come to its memory wait.");

            time.Advance(OpenTimeout);
            room.Dispose();
            await Eventually.HoldsAsync(() => reservations.Count == recorded + 2 || ConnectionProbe.Count(master) == 0,
                "The release did not reach the load.");
            time.DeliverDueTimers();

            var (frames, ended) = await expiring.ReceiveUntilOrTheEndAsync(frame => frame.Kind == FrameKindEnum.HelloReply);
            Assert.True(ended && frames.Count == 0,
                $"The load whose OpenTimeout was up was given the memory and loaded: {string.Join(", ", frames.Select(frame => frame.Kind))}.");
        }
        finally
        {
            room.Dispose();
        }
    }

    // The load is woken by a release and held before its attempt (the hook) while the master closes: the close
    // completes within the bound although SlowPeerTimeout lies beyond it, every native byte is returned and
    // no array of the connection stays reachable.
    [Fact]
    public async Task A_close_while_a_load_is_woken_for_its_attempt_completes_without_the_grace_and_leaves_nothing()
    {
        var allocator = new CountingNativeAllocator();
        var attempts = 0;
        var holdAt = int.MaxValue;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = _ =>
            {
                if (Interlocked.Increment(ref attempts) == Volatile.Read(ref holdAt))
                {
                    held.TrySetResult();
                    goOn.Task.Wait(Bound);
                }
            },
        }, OpenTimeout, Limit);
        var address = master.ListenUri!;
        TurnChild? child = null;
        LoadRoom? room = null;

        try
        {
            await using (await ReplicationNodes.OpenChildAsync(address))
            {
            }

            await ConnectionProbe.NoneAsync(master);
            await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The measured child still holds a capture.");
            room = LoadRoom.Leave(master, 0);
            Volatile.Write(ref holdAt, Volatile.Read(ref attempts) + 2);

            child = TurnChild.Start(master);
            await Eventually.HoldsAsync(() => Volatile.Read(ref attempts) == Volatile.Read(ref holdAt) - 1 && master.LoadTurns!.Held == 1,
                "The child did not come to its memory wait.");
            var weak = ConnectionProbe.Weak(master);

            room.Dispose();
            room = null;
            await held.Task.WaitAsync(Bound);

            var closing = master.CloseAsync().AsTask();
            goOn.TrySetResult();
            await closing.WaitAsync(Bound);

            allocator.ExpectEverythingReturned();
            ConnectionProbe.ExpectCollected(weak);
            await using var second = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, address);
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
}
