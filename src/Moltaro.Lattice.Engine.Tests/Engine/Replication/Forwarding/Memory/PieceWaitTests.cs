using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A piece of a forwarded request that the master's connection cannot hold keeps its frame and stops the reading
// of that connection; the connection waits in the line of memory and tries again only when a release leaves
// room for the piece. A test leaves exactly the room it needs (LoadRoom) and counts the attempts of the piece
// (EngineTestInputs.BeforeForwardedPieceReservation): the first when the piece joins the line. A request
// refused at the end of that wait is stated by ForwardedBodyRefusalTests.
public sealed class PieceWaitTests
{
    private const long Waiting = 1_000;

    // Half of the master's SlowPeerTimeout, its default.
    private static readonly TimeSpan MasterBound = new LatticeDatabaseOptions().SlowPeerTimeout / 2;

    // The insert takes three frames, and the status request of the same child follows them on its connection.
    [Fact]
    public async Task A_piece_the_master_cannot_hold_pauses_its_connection_and_the_request_commits_once_memory_is_released_with_no_attempt_before()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        var arms = nodes.Time.ArmCount;
        Task<LatticeWriteResult> writing;
        Task<LatticeOperationStatus> status;

        using (LoadRoom.Leave(nodes.Master, 0))
        {
            writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8, data: 2 * Protocol.MaxDataPayload)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(writing, 1);
            await nodes.ExpectPieceWaitingAsync(writing);
            await nodes.ExpectDeadlineArmedAsync(writing, arms);
            status = nodes.Child.GetOperationStatusAsync(nodes.LastOperation).AsTask();
            var armed = nodes.Time.ArmedTimers;

            nodes.Time.Advance(ForwardingNodes.Deadline - Tick);

            Assert.Equal(0, nodes.Time.DeliverDueTimers());
            Assert.Equal(armed, nodes.Time.ArmedTimers);
            Assert.True(nodes.Master.Budget.HasWaiter, "The piece no longer waits in the line of memory.");
            Assert.Single(nodes.PieceAttempts);
            Assert.False(writing.IsCompleted);
            Assert.False(status.IsCompleted, "The master answered a request it received after a piece it could not hold.");
        }

        var written = await writing.WaitAsync(Bound);

        Assert.True(written.Changed);
        Assert.Equal(2, nodes.PieceAttempts.Count);
        Assert.Contains((await status.WaitAsync(Bound)).State, new[] { LatticeOperationStateEnum.Pending, LatticeOperationStateEnum.Committed });
        Assert.Equal(2 * Protocol.MaxDataPayload, nodes.Master.Set<PieceSchema.Piece>().Get(Waiting)?.Data?.Length);
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }

    // The bytes of the piece are learnt from a first request of the same size, which waits with no room at all.
    // The room left for the second is two bytes short of its piece, and the room comes back once the piece has
    // been accepted, so that the estimate of the write fits.
    [Fact]
    public async Task A_waiting_piece_is_not_woken_by_a_free_after_which_its_bytes_do_not_fit()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        Task<LatticeWriteResult> first;
        long pieceBytes;

        using (LoadRoom.Leave(nodes.Master, 0))
        {
            first = pieces.InsertAsync(PieceSchema.Of(Waiting, 8)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(first, 1);
            pieceBytes = Assert.Single(nodes.PieceAttempts);
        }

        Assert.True((await first.WaitAsync(Bound)).Changed);
        var attempts = nodes.PieceAttempts.Count;

        var room = LoadRoom.Leave(nodes.Master, pieceBytes - 2);
        try
        {
            nodes.AtNextRequestFrame(room.Dispose);
            var second = pieces.InsertAsync(PieceSchema.Of(Waiting + 1, 8)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(second, attempts + 1);
            Assert.Equal(pieceBytes, nodes.PieceAttempts.Last());
            await nodes.ExpectPieceWaitingAsync(second);
            var frees = nodes.Master.Budget.Frees;

            room.Give(1);

            Assert.Equal(frees, nodes.Master.Budget.Frees);
            Assert.Equal(attempts + 1, nodes.PieceAttempts.Count);
            Assert.False(second.IsCompleted);

            room.Give(1);

            Assert.True((await second.WaitAsync(Bound)).Changed);
            Assert.Equal(attempts + 2, nodes.PieceAttempts.Count);
        }
        finally
        {
            room.Dispose();
        }

        Assert.Equal(Waiting + 1, nodes.Master.Set<PieceSchema.Piece>().Get(Waiting + 1)?.Id);
    }

    // A read holds the tables the growth of the primary index retired (ForwardingNodes.HoldRetiredMemoryAsync), and
    // nothing else is free: the piece waits. Once the read leaves, the master frees what it held, which wakes the
    // piece, and the write commits before any deadline.
    [Fact]
    public async Task A_piece_that_waits_while_a_read_holds_retired_memory_goes_on_once_the_read_leaves()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        using var read = await nodes.HoldRetiredMemoryAsync();

        using (LoadRoom.Leave(nodes.Master, 0))
        {
            var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(writing, 1);
            await nodes.ExpectPieceWaitingAsync(writing);

            Assert.Equal(1L, await read.ReleaseAsync());

            Assert.True((await writing.WaitAsync(Bound)).Changed);
        }

        Assert.Equal(Waiting, nodes.Master.Set<PieceSchema.Piece>().Get(Waiting)?.Id);
    }

    // The child allows a write 120 seconds and the master's own SlowPeerTimeout is 30, its default. Applied frames
    // wait unread behind a paused piece, so the piece waits at most half of the master's SlowPeerTimeout from the
    // start of the pause: the master never ends the connection of a child for a pause it made (DeliveryTail).
    [Fact]
    public async Task A_piece_waits_no_longer_than_half_of_the_masters_SlowPeerTimeout_when_its_call_has_longer_left()
    {
        await using var nodes = await ForwardingNodes.OpenAsync(timeLeft: TimeSpan.FromSeconds(120));
        var arms = nodes.Time.ArmCount;

        using (LoadRoom.Leave(nodes.Master, 0))
        {
            var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8, data: 2 * Protocol.MaxDataPayload)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(writing, 1);
            await nodes.ExpectDeadlineArmedAsync(writing, arms);
            await nodes.ExpectPieceWaitingAsync(writing);
            await nodes.ExpectEndedAtTheDeadlineAsync(writing, () => nodes.Master.Budget.HasWaiter, MasterBound);
        }

        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(Waiting));
        await nodes.ExpectTheChildKeptItsMasterAsync(Waiting + 1);
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }

    // Both nodes allow 30 seconds. The second request reaches the master while the first pauses the reading of the
    // connection, so its arrival counts from the start of that pause: when the first ends at half of its time left,
    // the time of the second is up too, and it ends Unavailable at once, not executed, instead of waiting until a
    // deadline that the child's own deadline for it precedes.
    [Fact]
    public async Task A_request_that_arrived_during_a_pause_of_the_reading_counts_its_arrival_from_the_start_of_the_pause()
    {
        var timeLeft = new LatticeDatabaseOptions().SlowPeerTimeout;
        await using var nodes = await ForwardingNodes.OpenAsync(timeLeft: timeLeft);
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        var arms = nodes.Time.ArmCount;

        using (LoadRoom.Leave(nodes.Master, 0))
        {
            var first = pieces.InsertAsync(PieceSchema.Of(Waiting, 8)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(first, 1);
            await nodes.ExpectDeadlineArmedAsync(first, arms);
            await nodes.ExpectPieceWaitingAsync(first);
            var unread = nodes.UnreadBytes;

            var second = pieces.InsertAsync(PieceSchema.Of(Waiting + 1, 8)).AsTask();
            await Eventually.HoldsAsync(() => nodes.UnreadBytes > unread, "The second request did not reach the master.");
            await nodes.ExpectEndedAtTheDeadlineAsync(first, () => nodes.Master.Budget.HasWaiter, timeLeft / 2);

            await Eventually.HoldsAsync(() => second.IsCompleted,
                "The second request waits on: its arrival did not count from the start of the pause it arrived in.");
            var failure = await Assert.ThrowsAsync<LatticeException>(() => second);
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.Null(failure.CommittedPosition);
        }

        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(Waiting));
        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(Waiting + 1));
        await nodes.ExpectTheChildKeptItsMasterAsync(Waiting + 2);
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }
}
