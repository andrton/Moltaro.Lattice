using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// The close of a child with writes in flight (the remarks of ILatticeDatabase.CloseAsync). The close is one
// operation and does not wait for the master:
// - A write whose reply has arrived and that waits for the child to apply it ends in
//   SynchronizationTimeout with the position the master committed it at: the write is committed, and the
//   child has not confirmed it as applied (docs/decisions/replication-and-hosting.md, "Completion of a
//   write forwarded through a child"). The child holds back its application
//   (EngineDatabase.SuspendApplying) and closes once the write has its reply and waits for its application
//   (EngineTestInputs.BeforeChildApplicationWait). The child waits for the application of a write beyond
//   the bound (ReplicationNodes.ChildWaitingBeyondTheBound), so that the write cannot end by its time.
// - A write sent whole whose reply has not arrived ends in IndeterminateOutcome. The persistence step of the
//   master holds it (HeldPersistence), so the master has received it whole and does not answer; the
//   close of the child completes meanwhile.
// - A write the sender of the child has not taken, and one it has sent only in part, end in Unavailable:
//   not executed. A link holds what the child sends (HeldChildLink) once a write of 32 MiB has begun, so
//   that the write is sent in part and a second one waits behind it; neither is executed by the master,
//   which receives a part of the first once the link lets it through, and then the end of the connection.
public sealed class ChildCloseTests
{
    private const int ThirtyTwoMebibytes = 32 * 1024 * 1024;

    [Fact]
    public async Task Write_whose_reply_has_arrived_ends_in_SynchronizationTimeout_with_its_committed_position_when_the_child_closes_before_applying_it()
    {
        var replied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(master.ListenUri!), new EngineTestInputs
        {
            BeforeChildApplicationWait = () => replied.TrySetResult(),
        });
        using var suspension = child.SuspendApplying();

        // Named before the write, from what the child has applied: a write is visible to a read on its
        // master before the master's position moves, so a position read after the write may not be its own.
        var sequence = PositionSequence.Of(child.Position) + 1;
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
        await replied.Task.WaitAsync(Bound);

        Assert.False(writing.IsCompleted, "The write completed while its child held back its application.");

        await child.CloseAsync().AsTask().WaitAsync(Bound);
        var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
        Assert.Equal(sequence, PositionSequence.Of(failure.CommittedPosition!.Value));
    }

    [Fact]
    public async Task Write_sent_whole_and_not_answered_ends_in_IndeterminateOutcome_and_the_close_does_not_wait_for_the_master()
    {
        var storage = new HeldPersistence(holding: false);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Persistence = storage });

        try
        {
            await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

            storage.Hold();
            var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
            await storage.NextAsync();

            await child.CloseAsync().AsTask().WaitAsync(Bound);

            var exception = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, exception.Error);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task Writes_not_taken_by_the_sender_or_sent_only_in_part_end_in_Unavailable_when_the_child_closes()
    {
        var delivery = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { DeliveryTime = delivery });
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs { Time = new StillTime() });
        var pieces = child.Set<PieceSchema.Piece>();
        await link.HoldOnceAcknowledgedAsync();

        var inPart = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes)).AsTask();
        await link.HeldAsync();
        var notTaken = pieces.InsertAsync(PieceSchema.Of(2, name: 8)).AsTask();

        await child.CloseAsync().AsTask().WaitAsync(Bound);

        var sentInPart = await Assert.ThrowsAsync<LatticeException>(() => inPart.WaitAsync(Bound));
        var neverSent = await Assert.ThrowsAsync<LatticeException>(() => notTaken.WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, sentInPart.Error);
        Assert.Equal(LatticeErrorEnum.Unavailable, neverSent.Error);

        // What the link held of the request reaches the master, and then the end of the connection.
        link.Release();
        await NothingRegistered.ExpectAsync(master, 100, delivery);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
    }
}
