using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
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

    // The close cancels the send, which does not call back what the system has taken: here the request leaves whole.
    [Fact]
    public async Task Write_whose_last_send_waits_ends_in_IndeterminateOutcome_when_the_child_closes_and_the_master_may_have_stored_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows takes a send whole that has to wait.");

        EngineDatabase child = null!;
        var closing = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var way = new HeldWay();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync, way.CopyAsync);
        child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs { Time = new StillTime(), ChildSocketSend = SendAsync });
        await using var _ = child;

        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(await Eventually.EndsAsync(writing)).Error);

        // The write ends inside the call that closes the child, before that call has returned.
        await (await closing.Task.WaitAsync(Bound)).WaitAsync(Bound);

        way.Release();
        await Eventually.HoldsAsync(() => ConnectionProbe.Count(master) == 0, "The master still runs the connection of the child.");
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));

        // On the thread of the sender: the child closes once the send of the request waits.
        ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            var closes = !closing.Task.IsCompleted && WireFrame.TakeAll(bytes.Span).Exists(frame => frame.Kind == FrameKindEnum.WriteRequest);
            if (closes)
            {
                way.Fill(socket);
            }

            var sending = socket.SendAsync(bytes, SocketFlags.None, cancellationToken);
            if (closes)
            {
                Assert.False(sending.IsCompleted, "The send of the request did not wait.");
                closing.SetResult(child.CloseAsync().AsTask());
            }

            return sending;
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
