using Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// The deadline of the master for a child, the sign of life of the child and the end of either node, all at one instant
// (docs/design/milestone-1-engine-contract.md, "Heartbeats"). Whatever comes first, nothing is left.
public sealed class SilenceTeardownProbes
{
    private const int Rounds = 15;

    // The child holds a lock and has a write under way.
    [Theory]
    [InlineData("the child closes")]
    [InlineData("the master closes")]
    [InlineData("both close")]
    [InlineData("the link is cut")]
    public async Task An_end_at_the_instant_of_the_deadline_and_of_a_heartbeat_leaves_no_timer_and_no_memory(string end)
    {
        var random = new Random(end.Length);
        for (var round = 0; round < Rounds; round++)
        {
            var silence = new ControlledTime();
            var signs = new SignsOfLife();
            var positions = new ControlledTime();
            var onMaster = new CountingNativeAllocator();
            var onChild = new CountingNativeAllocator();
            var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = silence, Allocator = onMaster });
            await using var relay = FrameRelay.Start(master.ListenUri!);
            var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), new EngineTestInputs
            {
                ChildSilenceTime = signs.Time,
                BeforeChildSendAdmission = signs.Sending,
                PositionWaitTime = positions,
                Allocator = onChild,
            });
            var following = child.FollowingTask!;
            var held = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
            await signs.CountFromTheLastSendAsync();
            await MasterWaitsAsync(silence);
            var write = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            using var start = new Barrier(4);

            await Task.WhenAll(
                At(start, random.Next(3_000), () => Advance(silence, SilenceTimeout)),
                At(start, random.Next(3_000), () => Advance(signs.Time, Interval)),
                At(start, random.Next(3_000), () => end is "the child closes" or "both close" ? child.CloseAsync().AsTask() : Cut(end, relay)),
                At(start, random.Next(3_000), () => end is "the master closes" or "both close" ? master.CloseAsync().AsTask() : Task.CompletedTask)).WaitAsync(Bound);

            // The cut, and the deadline that ends the connection of a master about to close, can take the transaction of a
            // write whose reply came: no connection brings it any more, and the write waits for its position until its
            // SynchronizationTimeout, which is the bound of this test.
            await Eventually.HoldsAsync(() =>
            {
                if (end is "the link is cut" or "the master closes")
                {
                    Advance(positions, Bound);
                }

                return write.IsCompleted;
            }, "The write has no outcome.");
            await BoundedWait.ForAsync(held.DisposeAsync().AsTask(), "The release of the lock");
            await BoundedWait.ForAsync(child.CloseAsync().AsTask(), "The close of the child");
            await BoundedWait.ForAsync(following, "The following of the child");
            await MasterServesAsync(master, children: 0);
            Assert.Equal(0, silence.LiveTimers);
            Assert.Equal(0, signs.Time.LiveTimers);
            var present = !master.GetLocalStatus().State.ToString().StartsWith("Clos", StringComparison.Ordinal) && master.Set<PieceSchema.Piece>().Get(1L) is not null;
            Assert.True(!write.IsCompletedSuccessfully || present || end is "the master closes" or "both close", "A write that succeeded is not there.");
            await BoundedWait.ForAsync(master.CloseAsync().AsTask(), "The close of the master");
            onMaster.ExpectEverythingReturned();
            onChild.ExpectEverythingReturned();
            Assert.Equal(0, master.Budget.Charged);
            Assert.Equal(0, child.Budget.Charged);
        }
    }

    // The connection ends at any moment after the first frame of the master, before or after the child begins to give
    // signs of life.
    [Fact]
    public async Task An_open_of_a_child_that_fails_at_any_moment_after_the_handshake_began_leaves_no_timer_and_no_memory_on_either_node()
    {
        var silence = new ControlledTime();
        var random = new Random(5);
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Patterned(1, 200_000));
        for (var round = 0; round < Rounds; round++)
        {
            var signs = new SignsOfLife();
            var allocator = new CountingNativeAllocator();
            var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            {
                answered.TrySetResult();
                return [frame];
            });
            var child = EngineDatabase.Create(ChildOptions(relay.Address), new EngineTestInputs { ChildSilenceTime = signs.Time, Allocator = allocator });
            using var leaving = new CancellationTokenSource();
            var opening = child.OpenAsync(leaving.Token).AsTask();
            await answered.Task.WaitAsync(Bound);
            await Task.Delay(TimeSpan.FromMilliseconds(random.NextDouble() * 12), TestContext.Current.CancellationToken);
            relay.Cut();
            Advance(signs.Time, Interval);

            // Without this the child tries the address again until its open times out.
            await leaving.CancelAsync();
            await Eventually.HoldsAsync(() => opening.IsCompleted, "The open of the child did not end.");
            await BoundedWait.ForAsync(child.DisposeAsync().AsTask(), "The end of the child");
            await MasterServesAsync(master, children: 0);

            Assert.Equal(0, signs.Time.LiveTimers);
            Assert.Equal(0, silence.LiveTimers);
            allocator.ExpectEverythingReturned();
            Assert.Equal(0, child.Budget.Charged);
        }
    }

    private static Task Cut(string end, FrameRelay relay)
    {
        if (end == "the link is cut")
        {
            relay.Cut();
        }

        return Task.CompletedTask;
    }

    private static Task At(Barrier start, int spins, Action action) => At(start, spins, () =>
    {
        action();
        return Task.CompletedTask;
    });

    private static Task At(Barrier start, int spins, Func<Task> action) => Task.Factory.StartNew(() =>
    {
        start.SignalAndWait(Bound);
        Thread.SpinWait(spins);
        return action();
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
}
