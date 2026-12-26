using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;

// Probes of the breaker, target 2: turns are never leaked or doubled. Many children start together, some
// leave at random points (connections of the test that reset, children disposed while they open); at no
// moment do more captures run, or more turns count as held, than the limit; every child that stays becomes
// Ready with the master's data, and the turns, the line and the captures count zero at the end.
public sealed class TurnRaceProbes
{
    [Theory]
    [InlineData(1, 11)]
    [InlineData(1, 23)]
    [InlineData(1, 37)]
    [InlineData(2, 41)]
    [InlineData(2, 53)]
    [InlineData(3, 67)]
    public async Task Many_children_that_start_together_and_leave_at_random_points_never_exceed_the_limit_and_settle_at_zero(int limit, int seed)
    {
        var random = new Random(seed);
        EngineDatabase? self = null;
        var maxCaptures = 0;
        var maxHeld = 0;

        void Sample()
        {
            if (Volatile.Read(ref self) is not { } master || master.Parts is not { } parts || master.LoadTurns is not { } turns)
            {
                return;
            }

            InterlockedMax(ref maxCaptures, parts.Delivery.ActiveCaptures);
            InterlockedMax(ref maxHeld, turns.Held);
        }

        await using var master = await TurnMaster.OpenAsync(limit, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeMasterSend = (_, _) =>
            {
                Sample();
                return ValueTask.CompletedTask;
            },
            BeforeChildLoadReservation = _ => Sample(),
        });
        Volatile.Write(ref self, master);
        var handshake = await Handshake.RecordSettledAsync(master);
        await Pieces.InsertAsync(master, 1, 40, dataBytes: 2048);
        var turns = master.LoadTurns!;

        var staying = new List<EngineDatabase>();
        var leaving = new List<EngineDatabase>();
        var peers = new List<Peer>();
        var tasks = new List<Task>();

        try
        {
            for (var index = 0; index < 16; index++)
            {
                switch (random.Next(4))
                {
                    case 0:
                    case 1:
                        var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound), new EngineTestInputs());
                        staying.Add(child);
                        tasks.Add(child.OpenAsync().AsTask());
                        break;

                    case 2:
                        var gone = EngineDatabase.Create(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound), new EngineTestInputs());
                        leaving.Add(gone);
                        var delay = random.Next(0, 30);
                        tasks.Add(LeaveWhileOpeningAsync(gone, delay));
                        break;

                    default:
                        var frames = random.Next(0, 4);
                        var inOrder = random.Next(2) == 0;
                        tasks.Add(PeerLeavesAsync(master.ListenUri!, handshake, frames, inOrder, peers));
                        break;
                }
            }

            await Task.WhenAll(tasks).WaitAsync(Bound);

            foreach (var child in staying)
            {
                Pieces.ExpectSameAt(master, child);
            }

            await Eventually.HoldsAsync(() => turns.Held == 0 && turns.Waiting == 0 && master.Counters.ActiveCaptures == 0,
                $"The turns did not settle: held {turns.Held}, waiting {turns.Waiting}, captures {master.Counters.ActiveCaptures}.");
            // A peer that resets after its load was sent leaves the claim of a child that may come back.
            await Eventually.HoldsAsync(() => TurnMaster.Cursors(master) - TurnMaster.Claims(master) == staying.Count,
                $"The master has {TurnMaster.Cursors(master)} cursors, {TurnMaster.Claims(master)} of them claims, for {staying.Count} children that stayed.");
            Assert.InRange(maxCaptures, 1, limit);
            Assert.InRange(maxHeld, 1, limit);
        }
        finally
        {
            foreach (var peer in peers)
            {
                peer.Dispose();
            }

            foreach (var child in staying.Concat(leaving))
            {
                await child.DisposeAsync();
            }
        }
    }

    // A holder ends its load while the first waiter's connection resets and the master closes, all at once;
    // the close completes within the bound, and the turns and the line of the instance count zero.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_turn_freed_while_its_waiter_resets_and_the_master_closes_leaks_no_turn(int order)
    {
        using var replies = new HeldReplies();
        var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { BeforeMasterSend = replies.WaitAsync });
        LoadTurns? turns = null;
        var peers = new List<Peer>();

        try
        {
            await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
            var handshake = await Handshake.RecordSettledAsync(master);
            turns = master.LoadTurns!;
            replies.Hold();

            for (var index = 0; index < 4; index++)
            {
                var peer = await Peer.ConnectAsync(master.ListenUri!);
                peers.Add(peer);
                await peer.SendAsync(handshake.Hello);

                if (index == 0)
                {
                    await replies.EnteredAsync(1);
                }
                else
                {
                    await TurnMaster.WaitingAsync(master, index);
                }
            }

            Action[] steps = [replies.PassOne, peers[1].Reset, () => _ = master.CloseAsync().AsTask()];
            var rotated = steps.Skip(order % 3).Concat(steps.Take(order % 3)).ToArray();

            if (order >= 3)
            {
                Parallel.Invoke(rotated);
            }
            else
            {
                foreach (var step in rotated)
                {
                    step();
                }
            }

            // A connection that became Ready has the grace of SlowPeerTimeout at the close (beyond the bound here):
            // the connections of the test end their sides, as a child does when it reads Closed.
            replies.Dispose();

            foreach (var peer in peers)
            {
                peer.Dispose();
            }

            await master.CloseAsync().AsTask().WaitAsync(Bound);
            Assert.Equal(0, turns.Held);
            Assert.Equal(0, turns.Waiting);
        }
        finally
        {
            replies.Dispose();

            foreach (var peer in peers)
            {
                peer.Dispose();
            }

            await master.DisposeAsync();
        }
    }

    // The clock of delivery moves while a waiter decides its wait: between the read that finds it not expired and
    // the read that computes what is left of its OpenTimeout, it moves to 1.5 ms beyond that OpenTimeout (a
    // stall of the thread of that length, as a pause of the collector makes). The master must still end the
    // waiter at its OpenTimeout: "The master, in turn, ends a waiting connection when no turn frees within its
    // own OpenTimeout."
    [Theory]
    [InlineData(0.5)]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(3.0)]
    public async Task A_waiter_whose_clock_moves_past_its_OpenTimeout_while_it_decides_its_wait_is_still_ended(double beyondMilliseconds)
    {
        var time = new ControlledTime();
        var openTimeout = TimeSpan.FromMinutes(10);

        // The holder keeps its turn before its HelloReply for longer than the bound of the wait below, so that no
        // freed turn wakes the waiter while the probe looks (HeldReplies would let it go at the bound).
        var holding = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DeliveryTime = time,
            DisableBackgroundMaintenance = true,
            BeforeMasterSend = async (bytes, token) =>
            {
                if (Volatile.Read(ref holding) == 1 && WireFrame.TryTake(bytes.Span, out var frame) && frame.Kind == FrameKindEnum.HelloReply)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(2 * Bound, token);
                }
            },
        }, openTimeout);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await Handshake.RecordSettledAsync(master);
        Volatile.Write(ref holding, 1);
        using var holder = await Peer.ConnectAsync(master.ListenUri!);
        await holder.SendAsync(handshake.Hello);
        await entered.Task.WaitAsync(Bound);
        var moved = 0;
        var reads = new List<string>();

        // The first read of the clock inside LoadTurn.WaitAsync is the one that finds the waiter not expired; the
        // clock moves right after it, before the read that computes what is left. The probe goes on only once the
        // waiter has armed its own timer, so that the steps below find that timer.
        void MoveInsideTheDecision()
        {
            var trace = Environment.StackTrace;
            var frame = trace.Split('\n').Select(line => line.Trim()).First(line => line.StartsWith("at Moltaro.Lattice.Engine", StringComparison.Ordinal) && !line.Contains("ControlledTime", StringComparison.Ordinal) && !line.Contains("TurnRaceProbes", StringComparison.Ordinal) && !line.Contains("TimeProvider", StringComparison.Ordinal));

            lock (reads)
            {
                reads.Add(frame);
            }

            if (frame.Contains("LoadTurn.WaitAsync(", StringComparison.Ordinal))
            {
                time.Advance(openTimeout + TimeSpan.FromMilliseconds(beyondMilliseconds));
                time.OnNextTimer(ArmedByTheWaiter);
                return;
            }

            time.OnNextTimestamp(MoveInsideTheDecision);
        }

        // ControlledTime calls it once a timer is added and armed.
        void ArmedByTheWaiter()
        {
            if (Environment.StackTrace.Contains("LoadTurn.WaitAtMostAsync(", StringComparison.Ordinal))
            {
                Volatile.Write(ref moved, 1);
                return;
            }

            time.OnNextTimer(ArmedByTheWaiter);
        }

        time.OnNextTimestamp(MoveInsideTheDecision);
        using var waiter = await Peer.ConnectAsync(master.ListenUri!);
        await waiter.SendAsync(handshake.Hello);
        await Eventually.HoldsAsync(() => Volatile.Read(ref moved) == 1, "The clock did not move inside the decision of the waiter.");

        // Whatever the waiter decided, another whole OpenTimeout passes on the clock of delivery.
        for (var step = 0; step < 4; step++)
        {
            time.Advance(openTimeout);
            time.DeliverDueTimers();
        }

        try
        {
            await Eventually.HoldsAsync(() => master.LoadTurns!.Waiting == 0,
                $"The waiter is still in the line four OpenTimeouts after its own passed, with no timer of its own (armed timers: {time.ArmedTimers}); the reads: {string.Join(" | ", reads)}.");
            var (frames, ended) = await waiter.ReceiveUntilOrTheEndAsync(_ => false);
            Assert.True(ended);
            Assert.Empty(frames);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static async Task LeaveWhileOpeningAsync(EngineDatabase child, int delay)
    {
        var opening = child.OpenAsync().AsTask();

        await Task.Delay(delay);
        await child.DisposeAsync();

        try
        {
            await opening.WaitAsync(Bound);
        }
        catch (Exception exception) when (exception is LatticeException or ObjectDisposedException or OperationCanceledException)
        {
            // A child closed during its open fails it.
        }
    }

    // A connection of the test sends a Hello, reads the frames given, then leaves by reset or in order.
    private static async Task PeerLeavesAsync(Uri address, Handshake handshake, int frames, bool inOrder, List<Peer> peers)
    {
        var peer = await Peer.ConnectAsync(address);

        lock (peers)
        {
            peers.Add(peer);
        }

        await peer.SendAsync(handshake.Hello);

        var read = 0;
        if (frames > 0)
        {
            await peer.ReceiveUntilOrTheEndAsync(_ => ++read == frames);
        }

        if (inOrder)
        {
            peer.Dispose();
        }
        else
        {
            peer.Reset();
        }
    }

    private static void InterlockedMax(ref int location, int value)
    {
        var seen = Volatile.Read(ref location);

        while (value > seen)
        {
            var exchanged = Interlocked.CompareExchange(ref location, value, seen);

            if (exchanged == seen)
            {
                return;
            }

            seen = exchanged;
        }
    }
}
