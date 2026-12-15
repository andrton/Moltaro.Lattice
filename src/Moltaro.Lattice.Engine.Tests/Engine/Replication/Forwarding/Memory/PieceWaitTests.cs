using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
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
            await nodes.ExpectDeadlineArmedAsync(writing, arms);
            status = nodes.Child.GetOperationStatusAsync(nodes.LastOperation).AsTask();
            var armed = nodes.Time.ArmedTimers;

            nodes.Time.Advance(ForwardingNodes.Deadline - ForwardingNodes.Tick);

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

        var room = LoadRoom.Leave(nodes.Master, pieceBytes - 2);
        try
        {
            nodes.AtNextRequestFrame(room.Dispose);
            var second = pieces.InsertAsync(PieceSchema.Of(Waiting + 1, 8)).AsTask();
            await nodes.ExpectPieceAttemptsAsync(second, 3);
            Assert.Equal(pieceBytes, nodes.PieceAttempts.Last());
            await Eventually.HoldsAsync(() => nodes.Master.Budget.HasWaiter, "The piece is not marked as the waiter of the budget.");
            var frees = nodes.Master.Budget.Frees;

            room.Give(1);

            Assert.Equal(frees, nodes.Master.Budget.Frees);
            Assert.Equal(3, nodes.PieceAttempts.Count);
            Assert.False(second.IsCompleted);

            room.Give(1);

            Assert.True((await second.WaitAsync(Bound)).Changed);
            Assert.Equal(4, nodes.PieceAttempts.Count);
        }
        finally
        {
            room.Dispose();
        }

        Assert.Equal(Waiting + 1, nodes.Master.Set<PieceSchema.Piece>().Get(Waiting + 1)?.Id);
    }
}
