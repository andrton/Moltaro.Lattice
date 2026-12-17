using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;

// Probes of the breaker, target 1: a forwarded write that ended Unavailable is never executed later (the brief,
// step 2, "The bound of the waits": "When it passes the write is withdrawn and replied Unavailable, not
// executed"). Its deadline passes while it is deferred behind a resolution, at the instant the read that holds
// its memory leaves, and while its piece is woken before its attempt; after the reply the stored data and the
// position do not move.
public sealed class UnavailableWriteProbes
{
    private const long Local = 1_000;

    private const long Withdrawn = 1_001;

    private const long Later = 1_002;

    // Both pieces and their two 512-byte registrations fit below the 3,712-byte local insert estimate.
    private const long Room = 2_048;

    private static readonly TimeSpan Apart = TimeSpan.FromSeconds(2);

    // An insert made on the master waits for a read in its resolution. Two forwarded inserts arrive behind it,
    // Apart from each other, and are deferred; the first ends at its deadline. Once the read leaves, the insert of
    // the master and the later forwarded insert commit at the next two positions, and the withdrawn one never.
    [Fact]
    public async Task A_deferred_forwarded_write_that_ended_Unavailable_is_never_executed_and_the_later_write_of_its_child_commits_after_the_resolution()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        var master = nodes.Master;
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        using var read = await nodes.HoldRetiredMemoryAsync();
        Task<LatticeWriteResult> local;
        Task<LatticeWriteResult> later;
        LatticePosition before;

        using (LoadRoom.Leave(master, Room))
        {
            var waits = RefusedWriteWait.Begins(master);
            local = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Local, 8)).AsTask();
            await RefusedWriteWait.ExpectWaitingAsync(waits, local);
            before = master.Position;

            var arms = nodes.Time.ArmCount;
            var withdrawn = pieces.InsertAsync(PieceSchema.Of(Withdrawn, 8)).AsTask();
            await nodes.ExpectDeadlineArmedAsync(withdrawn, arms);

            nodes.Time.Advance(Apart);
            arms = nodes.Time.ArmCount;
            later = pieces.InsertAsync(PieceSchema.Of(Later, 8)).AsTask();
            await nodes.ExpectDeadlineArmedAsync(later, arms);

            await nodes.ExpectEndedAtTheDeadlineAsync(withdrawn, () => master.Counters.QueuedWrites == 3, ForwardingNodes.Deadline - Apart);
            Assert.False(later.IsCompleted, "The later forwarded write ended with the one before it.");
            Assert.Equal(before, master.Position);
        }

        Assert.Equal(1L, await read.ReleaseAsync());
        var committed = await local.WaitAsync(Bound);
        var after = await later.WaitAsync(Bound);

        Assert.Equal(before.Sequence + 1, committed.Position.Sequence);
        Assert.Equal(before.Sequence + 2, after.Position.Sequence);
        await nodes.ExpectTheChildKeptItsMasterAsync(Later + 1);
        Assert.Equal(before.Sequence + 3, master.Position.Sequence);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(Withdrawn));
        Assert.Null(nodes.Child.Set<PieceSchema.Piece>().Get(Withdrawn));
        ExpectAtRest(master, nodes.Allocator);
    }

    // The deadline of the forwarded write has come on the operation clock, and its timer is not delivered yet,
    // when the read that holds the memory it waits for leaves: the memory freed at that instant is not given to
    // it, as a load's is not at the instant of its OpenTimeout (the brief, step 1, test 5).
    [Fact]
    public async Task A_forwarded_write_in_its_resolution_is_not_executed_when_the_read_leaves_at_the_instant_of_its_deadline()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        using var read = await nodes.HoldRetiredMemoryAsync();
        var position = nodes.Master.Position;
        var arms = nodes.Time.ArmCount;
        Task<LatticeWriteResult> writing;
        bool executed;

        using (nodes.LeaveAtNextRequestFrame(0))
        {
            var waits = RefusedWriteWait.Begins(nodes.Master);
            writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Local, 8)).AsTask();
            await RefusedWriteWait.ExpectWaitingAsync(waits, writing);
            await nodes.ExpectDeadlineArmedAsync(writing, arms);

            nodes.Time.Advance(ForwardingNodes.Deadline);
            Assert.Equal(1L, await read.ReleaseAsync());
            executed = await Record.ExceptionAsync(() => writing.WaitAsync(Bound)) is null;
        }

        nodes.Time.DeliverDueTimers();
        Assert.False(executed, $"The write was executed at {nodes.Master.Position} after its deadline had passed on the operation clock.");
        var failure = await Assert.ThrowsAsync<LatticeException>(() => writing);
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(position, nodes.Master.Position);
        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(Local));
    }

    // The piece waits with no room. Its room is released, and before its next attempt its deadline passes and its
    // timer is delivered (BreakerNodes.BeforePiece): the wait has ended, so the request is given up, Unavailable,
    // and nothing of it is executed.
    [Fact]
    public async Task A_piece_whose_deadline_passed_after_it_was_woken_and_before_its_attempt_ends_Unavailable_and_is_not_executed()
    {
        await using var nodes = await BreakerNodes.OpenAsync();
        var master = nodes.Master;
        var position = master.Position;
        Task<LatticeWriteResult> writing;
        bool executed;

        using (LoadRoom.Leave(master, 0))
        {
            nodes.BeforePiece = (attempt, _) =>
            {
                if (attempt == 2)
                {
                    nodes.Time.Advance(ForwardingNodes.Deadline);
                    nodes.Time.DeliverDueTimers();
                }
            };

            writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Local, 8)).AsTask();
            await Eventually.HoldsAsync(() => writing.IsCompleted || (nodes.PieceAttempts.Count == 1 && master.Budget.HasWaiter),
                "The piece of the request did not come to wait in the line of memory.");
            Assert.False(writing.IsCompleted, "The write ended instead of waiting for the memory of its piece.");
        }

        executed = await Record.ExceptionAsync(() => writing.WaitAsync(Bound)) is null;
        Assert.False(executed, $"The write was executed at {master.Position} after its deadline had passed and its timer was delivered.");
        var failure = await Assert.ThrowsAsync<LatticeException>(() => writing);
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(position, master.Position);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(Local));
    }
}
