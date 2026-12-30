using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// What belongs to a connection ends with it, on both nodes. A child loses its master a hundred times, each time with a
// lock it holds, a lock request, a write and a delete on their way that no answer ends, and a wait for a position over
// all of them. The master never sees the two writes, so that it keeps no receipt of them.
public sealed class HundredLossesTests
{
    private const int Losses = 100;

    // Between two attempts. A loss soon after a return is followed by a pause.
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(1);

    [Fact]
    public async Task A_child_that_lost_its_master_a_hundred_times_and_its_master_hold_what_they_held_after_the_first_time()
    {
        // One clock for each part, so that the test counts the timers that each part of a node holds.
        var clocks = Enumerable.Range(0, 7).Select(_ => new ControlledTime()).ToArray();
        await using var master = await OpenMasterAsync(new EngineTestInputs
        {
            OperationTime = clocks[0],
            DeliveryTime = clocks[1],
            SilenceTime = clocks[2],
            ChildSilenceTime = clocks[3],
        });
        await InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        var withheld = true;
        link.FromChild = (_, frame) =>
            ValueTask.FromResult<WireFrame?>(Volatile.Read(ref withheld) && frame.Kind == FrameKindEnum.WriteRequest ? Heartbeat(frame) : frame);
        var delivery = clocks[4];
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(link.Address, Pause, Pause), new EngineTestInputs
        {
            DeliveryTime = delivery,
            OperationTime = clocks[5],
            SilenceTime = clocks[6],
        });
        await using var other = await master.Locks.AcquireExclusiveAsync("held by the master").AsTask().WaitAsync(Bound);
        var missed = Ahead(master.Position, 1);
        var waiting = child.WaitForPositionAsync(missed, ReplicationNodes.BeyondTheBound).AsTask();
        var connections = new List<WeakReference>();
        Held? first = null;

        for (var loss = 1; loss <= Losses; loss++)
        {
            await LoseAsync(loss);
            await PassAsync(loss + 1);
            first ??= await RestAsync(expected: null);
        }

        await RestAsync(first);
        Assert.False(waiting.IsCompleted);
        Volatile.Write(ref withheld, false);
        Assert.Equal(missed, (await InsertAsync(child, 2).WaitAsync(Bound)).Position);
        await waiting.WaitAsync(Bound);
        ConnectionProbe.ExpectCollected(connections);

        async Task LoseAsync(int loss)
        {
            await MasterServesAsync(master, 1);
            connections.AddRange(ConnectionProbe.Weak(master));
            connections.Add(Following(child));
            await using var handle = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
            var locking = child.Locks.AcquireSharedAsync("held by the master").AsTask();
            Task[] writes = [InsertAsync(child, 100), child.Set<PieceSchema.Piece>().DeleteAsync(1L).AsTask()];
            var pass = await link.PassAsync(loss);
            await Eventually.HoldsAsync(() => pass.FromChild.Count(frame => frame.Kind == FrameKindEnum.WriteRequest) == writes.Length,
                "The child did not send its writes.");
            link.Cut();
            await ErrorAsync(locking, LatticeErrorEnum.Unavailable);
            await ErrorAsync(writes[0], LatticeErrorEnum.IndeterminateOutcome);
            await ErrorAsync(writes[1], LatticeErrorEnum.IndeterminateOutcome);
            Assert.True(handle.LockLostToken.IsCancellationRequested);
            await pass.ChildEndedAsync();
            await pass.MasterEndedAsync();
        }

        // Its clock goes on through the pauses.
        async Task PassAsync(int number)
        {
            await Eventually.HoldsAsync(() =>
            {
                delivery.Advance(Pause);
                delivery.DeliverDueTimers();
                return link.Passes.Count >= number;
            }, () => $"The child connected {link.Passes.Count} times, not {number}: it did not come back to its master by itself.");
            await ResumedAsync(child, link, number);
        }

        // What both nodes hold now, once it is what was expected.
        async Task<Held> RestAsync(Held? expected)
        {
            await MasterServesAsync(master, 1);
            await ReplicationNodes.WaitForAcknowledgementAsync(master);
            if (expected is null)
            {
                await Eventually.HoldsAsync(() => clocks[5].LiveTimers == 0, "The child still counts the time of a lock request that ended.");

                // A child makes the timer of its sends at the first send on a connection.
                await Eventually.HoldsAsync(() => delivery.LiveTimers == 1, "The child sent nothing on its new connection.");

                // The child is back before its master waits on the connection, to send and for the next byte.
                await Eventually.HoldsAsync(() => clocks[2].LiveTimers == 1 && clocks[3].LiveTimers == 1,
                    "The master does not serve the new connection.");
            }

            if (expected is { } before)
            {
                await Eventually.HoldsAsync(() => Now() == before, () => $"The nodes hold {Now()}, and after the first loss {before}.");
            }

            return Now();
        }

        Held Now() => new(master.Budget.Charged, child.Budget.Charged, string.Join(' ', clocks.Select(clock => clock.LiveTimers)));
    }

    // What follows the master on the connection the child has now. No strong reference leaves the method.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Following(EngineDatabase child) => new(child.Follower);

    // The charges of both nodes and the timers of each of their clocks.
    private readonly record struct Held(long Master, long Child, string Timers);
}
