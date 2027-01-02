using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;

// Probes of the breaker, target 4: the time left in the head of a forwarded request (milestone-1-engine-contract.md,
// "The requests of a child on the master": "a time left that is positive and at most a day"). The child's sends
// pass through ChildSends, which changes the head of the next request: zero and negative values, one tick above a
// day and a truncated head are not valid, and the master ends the connection without executing the request; one
// day and one tick are valid, and a piece that waits ends at half of them, or at half of the master's SlowPeerTimeout
// when that is earlier. The time left written at take after a wait in the child's queue of all but one tick is that
// tick.
public sealed class TimeLeftProbes
{
    // A request a child never sends: the master ends the connection, as for any request that is not valid, and
    // replies nothing; the write is not executed, its call ends IndeterminateOutcome, and the child loses its
    // master (ConnectionLost).
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(TimeSpan.TicksPerDay + 1)]
    [InlineData(long.MinValue)]
    [InlineData(long.MaxValue)]
    public async Task A_request_whose_time_left_is_not_positive_or_beyond_a_day_ends_the_connection_and_is_not_executed(long ticks)
    {
        using var sends = new ChildSends();
        await using var nodes = await BreakerNodes.OpenAsync(send: sends.SendAsync, relay: true);

        sends.ChangeNext(payload => ChildSends.WithTimeLeft(payload, ticks));

        await ExpectTheConnectionEndedAsync(nodes, full: null);
    }

    // The body of a request of one frame ends inside its time left. With room for its piece the request is checked
    // whole; without room, a request of one frame is read in place, and its head is read the same way.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_whose_head_ends_inside_its_time_left_ends_the_connection_and_is_not_executed(bool room)
    {
        using var sends = new ChildSends();
        await using var nodes = await BreakerNodes.OpenAsync(send: sends.SendAsync, relay: true);
        var full = room ? null : LoadRoom.Leave(nodes.Master, 0);

        sends.ChangeNext(payload => ChildSends.Cut(payload, ForwardPayload.HeadLength - 1));

        await ExpectTheConnectionEndedAsync(nodes, full);
    }

    // The largest time left a child gives: a piece the master cannot hold waits until the earlier of half of it,
    // twelve hours, and half of the master's SlowPeerTimeout from the start of the pause, which here is its default,
    // and not a tick less; the child keeps its master. That option is at most one day, so the master's bound cannot
    // be set beyond twelve hours, and the earlier is the master's: fifteen seconds.
    [Fact]
    public async Task A_piece_of_a_request_with_one_day_left_waits_until_the_earlier_of_its_two_bounds_and_the_child_keeps_its_master()
    {
        var halfOfTheTimeLeft = TimeSpan.FromDays(1) / 2;
        var halfOfTheMastersTimeout = new LatticeDatabaseOptions().SlowPeerTimeout / 2;
        var end = halfOfTheMastersTimeout < halfOfTheTimeLeft ? halfOfTheMastersTimeout : halfOfTheTimeLeft;
        Assert.Equal(TimeSpan.FromSeconds(15), end);

        using var sends = new ChildSends();
        await using var nodes = await BreakerNodes.OpenAsync(send: sends.SendAsync);
        var position = nodes.Master.Position;
        Task<LatticeWriteResult> writing;

        using (LoadRoom.Leave(nodes.Master, 0))
        {
            sends.ChangeNext(payload => ChildSends.WithTimeLeft(payload, TimeSpan.TicksPerDay));
            writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            await PieceWaitsAsync(nodes, writing);

            nodes.Time.Advance(end - Tick);
            nodes.Time.DeliverDueTimers();
            Assert.False(writing.IsCompleted, "The piece ended before the earlier of its two bounds.");

            nodes.Time.Advance(Tick);
            await Eventually.HoldsAsync(() =>
            {
                nodes.Time.DeliverDueTimers();
                return writing.IsCompleted;
            }, "The piece did not end at the earlier of its two bounds.");
        }

        var failure = await Assert.ThrowsAsync<LatticeException>(() => writing);
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(position, nodes.Master.Position);
        await ExpectTheChildKeptItsMasterAsync(nodes, 2);
    }

    // The least time left: half of one tick is no time, so a piece the master cannot hold is given up at once,
    // Unavailable and not executed, and the child keeps its master.
    [Fact]
    public async Task A_piece_of_a_request_with_one_tick_left_is_given_up_at_once_and_the_child_keeps_its_master()
    {
        using var sends = new ChildSends();
        await using var nodes = await BreakerNodes.OpenAsync(send: sends.SendAsync);
        var position = nodes.Master.Position;

        using (LoadRoom.Leave(nodes.Master, 0))
        {
            sends.ChangeNext(payload => ChildSends.WithTimeLeft(payload, 1));
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound));

            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.Null(failure.CommittedPosition);
        }

        Assert.Equal(position, nodes.Master.Position);
        await ExpectTheChildKeptItsMasterAsync(nodes, 2);
    }

    // A status request is held in its send while an insert waits in the child's queue; the clock of delivery moves
    // to one tick before the insert's deadline. Taken then, the insert carries one tick: a master that does not
    // wait for it commits it, and one that would have to wait for its piece gives it up at once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_call_taken_one_tick_before_its_deadline_carries_one_tick(bool waits)
    {
        using var sends = new ChildSends();
        await using var nodes = await BreakerNodes.OpenAsync(send: sends.SendAsync);
        var first = await nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        var held = sends.HoldNext();
        var status = nodes.Child.GetOperationStatusAsync(first.OperationId).AsTask();
        await held.ReachedAsync(status);
        using var full = waits ? LoadRoom.Leave(nodes.Master, 0) : null;

        var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)).AsTask();
        await Eventually.HoldsAsync(() => writing.IsCompleted || nodes.Sender?.QueuedCount == 1,
            "The insert did not wait in the queue of the child.");
        nodes.ChildTime.Advance(ForwardingNodes.TimeLeft - Tick);
        held.Release();

        if (waits)
        {
            var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(2L));
        }
        else
        {
            Assert.True((await writing.WaitAsync(Bound)).Changed);
        }

        await status.WaitAsync(Bound);
        Assert.Equal([ForwardingNodes.TimeLeft.Ticks, ForwardingNodes.TimeLeft.Ticks, 1L], sends.Heads);
    }

    // The room the probe left on the master is given back before the master is checked at rest.
    private static async Task ExpectTheConnectionEndedAsync(BreakerNodes nodes, IDisposable? full)
    {
        var position = nodes.Master.Position;

        var failure = await Assert.ThrowsAsync<LatticeException>(() =>
            nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
        Assert.Null(failure.CommittedPosition);
        await Eventually.HoldsAsync(() => nodes.Child.GetLocalStatus() is { Connection: LatticeConnectionStateEnum.Disconnected, Reason: LatticeStatusReasonEnum.ConnectionLost },
            "The child kept the connection the master ended.");
        await Eventually.HoldsAsync(nodes.HoldsNoConnection, "The master kept the connection of a request that was not valid.");
        Assert.Equal(position, nodes.Master.Position);
        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(1L));
        full?.Dispose();
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }

    private static async Task PieceWaitsAsync(BreakerNodes nodes, Task writing)
    {
        await Eventually.HoldsAsync(() => writing.IsCompleted || (nodes.PieceAttempts.Count == 1 && nodes.Master.Budget.HasWaiter),
            "The piece did not come to wait in the line of memory.");
        if (writing.IsCompleted)
        {
            await writing;
            Assert.Fail("The write ended instead of waiting for the memory of its piece.");
        }
    }

    private static async Task ExpectTheChildKeptItsMasterAsync(BreakerNodes nodes, long key)
    {
        Assert.Equal(LatticeConnectionStateEnum.Connected, nodes.Child.GetLocalStatus().Connection);
        Assert.True((await nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(key, 8)).AsTask().WaitAsync(Bound)).Changed);
        Assert.Equal(key, nodes.Master.Set<PieceSchema.Piece>().Get(key)?.Id);
    }
}
