using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A loss ends no wait for a position: the child may come back within the time of the wait. The waits run on a clock that
// only the test moves.
public sealed class PositionWaitsOverALossTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    // The row of a child that lost its master, and its way back.
    [Fact]
    public async Task Waits_begun_before_and_after_the_loss_go_on_while_the_child_tries_again_and_succeed_when_it_is_back()
    {
        await using var master = await OpenMasterAsync();
        await InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var ahead = Ahead(master.Position, 2);
        var before = child.WaitForPositionAsync(ahead, ReplicationNodes.BeyondTheBound).AsTask();

        link.Cut(refusing: true);
        await AwayAsync(child, LatticeStatusReasonEnum.ConnectionLost);
        var after = child.WaitForPositionAsync(ahead, ReplicationNodes.BeyondTheBound).AsTask();
        await link.AttemptAsync(4);
        await ExpectAwayAsync(child, LatticeStatusReasonEnum.ConnectionLost, held: 1, before);
        Assert.False(after.IsCompleted);
        Assert.Equal(0, child.GetLocalStatus().QueuedWrites);

        await InsertAsync(master, 2);
        Assert.Equal(ahead, (await InsertAsync(master, 3)).Position);
        link.Refusing = false;
        await Task.WhenAll(before, after).WaitAsync(Bound);
        Assert.Equal([1, 2, 3], KeysOf(child));
        await ResumedAsync(child, link);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wait_on_a_child_that_does_not_come_back_ends_when_its_own_time_is_up_and_not_a_tick_before(bool begunBeforeTheLoss)
    {
        var waits = new ControlledTime();
        await using var master = await OpenMasterAsync();
        await InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link, new EngineTestInputs { PositionWaitTime = waits });
        var ahead = Ahead(master.Position, 1);
        var waiting = begunBeforeTheLoss ? child.WaitForPositionAsync(ahead, Patience).AsTask() : null;
        link.Cut(refusing: true);
        await AwayAsync(child, LatticeStatusReasonEnum.ConnectionLost);
        waiting ??= child.WaitForPositionAsync(ahead, Patience).AsTask();

        await ExpectItsOwnTimeAsync(waits, waiting);
    }

    // All of its time but a millisecond, the least a timer is armed for, passes before the loss. The clock then moves by
    // milliseconds: a wait that looks at it just before it moves ends as much later.
    [Fact]
    public async Task The_time_of_a_wait_counts_from_its_call_over_a_loss_and_a_return()
    {
        var waits = new ControlledTime();
        var patience = TimeSpan.FromDays(1);
        var last = TimeSpan.FromMilliseconds(1);
        await using var master = await OpenMasterAsync();
        await InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link, new EngineTestInputs { PositionWaitTime = waits });
        var waiting = child.WaitForPositionAsync(Ahead(master.Position, 1), patience).AsTask();
        await Eventually.HoldsAsync(() => waits.HasTimerDueIn(patience), "The wait armed no timer for its own time.");
        waits.Advance(patience - last);
        link.Cut(refusing: true);
        await AwayAsync(child, LatticeStatusReasonEnum.ConnectionLost);
        link.Refusing = false;
        await ResumedAsync(child, link);
        await Eventually.HoldsAsync(() => waits.HasTimerDueIn(last), "The wait has more left than what remained of its time.");
        Assert.False(waiting.IsCompleted, "The wait ended before its own time was up.");

        await Eventually.HoldsAsync(() =>
        {
            waits.Advance(last);
            waits.DeliverDueTimers();
            return waiting.IsCompleted;
        }, "The wait goes on although its own time is up.");
        await ErrorAsync(waiting, LatticeErrorEnum.SynchronizationTimeout);
    }

    // The store fails over during the loss. One position is of a write the next master never had, and that master uses its
    // sequence again; the other is of the next leadership, which the child does not know yet. The two masters of that
    // leadership are made of two copies of one store and one random half: the first says the position before the second,
    // to which the child returns, has reached it.
    [Fact]
    public async Task Waits_begun_during_the_loss_are_decided_by_the_leaderships_of_the_master_the_child_returns_to()
    {
        const uint nonce = 7;
        var (store, _) = await FailoverNodes.LedByAsync(1);
        await using var first = await FailoverNodes.OpenMasterAsync(store);
        await using var link = ReturningLink.Start(first.ListenUri!);
        await using var child = await OpenChildAsync(link);
        await Eventually.AtAsync(child, (await InsertAsync(first, 2)).Position);
        var (standby, twinStore) = (store.Copy(), store.Copy());
        link.Cut(refusing: true);
        await AwayAsync(child, LatticeStatusReasonEnum.ConnectionLost);

        var gone = (await InsertAsync(first, 3)).Position;
        await using var twin = await FailoverNodes.OpenMasterAsync(twinStore, nonce);
        var next = (await InsertAsync(twin, 4)).Position;
        Assert.Equal(gone.Sequence, next.Sequence);
        var lost = child.WaitForPositionAsync(gone, ReplicationNodes.BeyondTheBound).AsTask();
        var coming = child.WaitForPositionAsync(next, ReplicationNodes.BeyondTheBound).AsTask();

        await using var master = await FailoverNodes.OpenMasterAsync(standby, nonce);
        link.LeadTo(master.ListenUri!);
        link.Refusing = false;
        await ResumedAsync(child, link);
        Assert.Equal(next, (await InsertAsync(master, 4)).Position);

        await ErrorAsync(lost, LatticeErrorEnum.HistoryMismatch);
        await coming.WaitAsync(Bound);
    }

    // The master committed the write and answered; the change itself did not arrive before the loss.
    [Fact]
    public async Task A_write_that_committed_waits_for_its_change_across_the_loss_and_returns_its_result_when_the_child_is_back()
    {
        await using var nodes = await CommittedWrite.OpenAsync(synchronization: ReplicationNodes.BeyondTheBound);
        nodes.Link.Cut(refusing: true);
        await nodes.Link.AttemptAsync(4);
        Assert.False(nodes.Writing.IsCompleted, "The write ended at the loss of the master although its change can still arrive.");

        nodes.Link.Refusing = false;
        var written = await nodes.Writing.WaitAsync(Bound);
        Assert.True(written.Changed);
        Assert.Equal(nodes.Master.Position, written.Position);
        Assert.Equal([1], KeysOf(nodes.Child));
        await ResumedAsync(nodes.Child, nodes.Link);
    }

    [Fact]
    public async Task A_write_that_committed_reports_SynchronizationTimeout_with_its_position_when_the_child_is_not_back_in_time()
    {
        await using var nodes = await CommittedWrite.OpenAsync(Patience);
        nodes.Link.Cut(refusing: true);
        await AwayAsync(nodes.Child, LatticeStatusReasonEnum.ConnectionLost);

        var failure = await ExpectItsOwnTimeAsync(nodes.Waits, nodes.Writing);
        Assert.Equal(nodes.Master.Position, failure.CommittedPosition);
        Assert.Null(nodes.Child.Set<PieceSchema.Piece>().Get(1L));
    }

    private static async Task<LatticeException> ExpectItsOwnTimeAsync(ControlledTime waits, Task waiting)
    {
        await Eventually.HoldsAsync(() => waits.HasTimerDueIn(Patience) || waiting.IsCompleted, "The wait armed no timer for its own time.");
        waits.Advance(Patience - Tick);
        waits.DeliverDueTimers();
        Assert.False(waiting.IsCompleted, "The wait ended before its own time was up.");
        waits.Advance(Tick);
        waits.DeliverDueTimers();
        var failure = await Assert.ThrowsAsync<LatticeException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
        return failure;
    }

    // A write through a child that has its reply, on a connection that withholds its change.
    private sealed class CommittedWrite : IAsyncDisposable
    {
        public EngineDatabase Master { get; private set; } = null!;

        public EngineDatabase Child { get; private set; } = null!;

        public ReturningLink Link { get; private set; } = null!;

        public ControlledTime Waits { get; } = new();

        public Task<LatticeWriteResult> Writing { get; private set; } = null!;

        public static async Task<CommittedWrite> OpenAsync(TimeSpan synchronization)
        {
            var nodes = new CommittedWrite();
            using var waiting = new HeldEngineCallback();
            try
            {
                nodes.Master = await OpenMasterAsync();
                nodes.Link = ReturningLink.Start(nodes.Master.ListenUri!);
                nodes.Link.FromMaster = (pass, frame) =>
                    ValueTask.FromResult<WireFrame?>(pass.Number == 1 && frame.Kind == FrameKindEnum.Transaction ? Heartbeat(frame) : frame);
                nodes.Child = await OpenChildAsync(nodes.Link, new EngineTestInputs
                {
                    PositionWaitTime = nodes.Waits,
                    BeforeChildApplicationWait = waiting.Hold,
                }, synchronization);
                nodes.Writing = InsertAsync(nodes.Child, 1);
                await waiting.ReachedAsync(nodes.Writing);
                waiting.Release();
                await Eventually.HoldsAsync(() => nodes.Waits.HasTimerDueIn(synchronization), "The write does not wait for its change.");
                return nodes;
            }
            catch
            {
                await nodes.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Child is not null)
            {
                await Child.DisposeAsync();
            }

            if (Link is not null)
            {
                await Link.DisposeAsync();
            }

            if (Master is not null)
            {
                await Master.DisposeAsync();
            }
        }
    }
}
