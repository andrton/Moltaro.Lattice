using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A write through a child whose connection to its master ends (docs/design/milestone-1-engine-contract.md,
// "Replication transport and initial loading"). Without a definitive reply the child needs proof
// of non-execution, such as a timely Closed, to report Unavailable. The last byte may have reached
// the master even if the socket never reports completion.
// - The connection ends before the sender could submit the last byte. The child reports
//   Unavailable and the master executes nothing. A link holds what the child sends
//   once a write of 32 MiB has begun (HeldChildLink) and is cut. That a master drops a request whose last
//   frame it did not receive is stated with a child made by hand (IncompleteRequestTests).
// - The connection ends after the master received the whole request and before the reply: the outcome is
//   not known to the child, IndeterminateOutcome, never Unavailable; the request, received whole, runs
//   although its connection ended. The persistence step of the master holds it (HeldPersistence) while a
//   link between the two (LoopbackLink) is cut; released, the master has executed it.
// - The same, when the connection ends in order without the frame Closed: IndeterminateOutcome too.
// - The connection ends while a write holds its reply and waits for its application: the call waits on, and
//   ends at its own time in SynchronizationTimeout with the committed position.
// - A child without a connection to its master refuses a write with Unavailable: here
//   one that stopped following because a transaction it received was not valid, which a relay
//   (FrameRelay) damaged; it ends its connection, and a write through it afterwards changes nothing on the
//   master.
public sealed class LostConnectionTests
{
    [Fact]
    public async Task Connection_that_ends_while_the_child_sends_a_request_gives_Unavailable_and_the_master_executes_nothing()
    {
        var delivery = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { DeliveryTime = delivery });
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs { Time = new StillTime() });
        await link.HoldOnceAcknowledgedAsync();

        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8, data: 32 * 1024 * 1024)).AsTask();
        await link.HeldAsync();
        link.Cut();

        var exception = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, exception.Error);
        await NothingRegistered.ExpectAsync(master, 100, delivery);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
    }

    [Fact]
    public async Task Connection_that_ends_after_the_master_received_the_whole_request_gives_IndeterminateOutcome_and_the_write_runs()
    {
        var storage = new HeldPersistence(holding: false);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Persistence = storage });

        try
        {
            await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
            await using var child = await ReplicationNodes.OpenChildAsync(link.Address);

            storage.Hold();
            var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
            await storage.NextAsync();
            link.Cut();

            var exception = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));

            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, exception.Error);

            storage.ReleaseAll();
            await Eventually.HoldsAsync(() => master.Set<PieceSchema.Piece>().Get(1L) is not null, "The master did not execute the request it had received whole.");
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    // An end in order of the connection alone says nothing about execution: a killed process can produce
    // one, so without the frame Closed a write sent whole and not answered stays IndeterminateOutcome,
    // never Unavailable "not executed" (docs/design/milestone-1-engine-contract.md, "Replication transport
    // and initial loading"). The link ends its side toward the child in order, the end of the stream
    // without a reset and without Closed, while the persistence step of the master holds the write it
    // received whole; released, the master executes it.
    [Fact]
    public async Task Connection_that_ends_in_order_without_Closed_after_the_master_received_the_whole_request_gives_IndeterminateOutcome()
    {
        var storage = new HeldPersistence(holding: false);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Persistence = storage });

        try
        {
            await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
            await using var child = await ReplicationNodes.OpenChildAsync(link.Address);

            storage.Hold();
            var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
            await storage.NextAsync();
            link.EndToChildInOrder();

            var exception = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));

            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, exception.Error);

            storage.ReleaseAll();
            await Eventually.HoldsAsync(() => master.Set<PieceSchema.Piece>().Get(1L) is not null, "The master did not execute the request it had received whole.");
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    // A write that holds its reply and waits for its application when the connection ends: the position can
    // arrive once the child is back, which the relay does not let it be here, so the wait goes on until its
    // time is up, with SynchronizationTimeout and the position the master committed the write at. The relay
    // holds back the transaction of the write, so that the child takes the reply and waits; the next
    // transaction of the master then does not follow the one the child applied last, the child refuses it and
    // ends its connection.
    [Fact]
    public async Task Write_that_has_its_reply_waits_on_when_the_connection_ends_and_ends_in_SynchronizationTimeout_with_its_committed_position()
    {
        var waits = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var dropsTheNextTransaction = false;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != FrameKindEnum.Transaction || !Volatile.Read(ref dropsTheNextTransaction))
            {
                return [frame];
            }

            Volatile.Write(ref dropsTheNextTransaction, false);
            return [];
        });
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(relay.Address),
            new EngineTestInputs { PositionWaitTime = waits });

        // Named before the write, from what the child has applied: a write is visible to a read on its
        // master before the master's position moves, so a position read after the write may not be its own.
        var committed = ForwardPayload.PositionOf(ForwardPayload.HistoryOf(child.Position), PositionSequence.Of(child.Position) + 1);

        Volatile.Write(ref dropsTheNextTransaction, true);
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
        await Eventually.HoldsAsync(() => master.Set<PieceSchema.Piece>().Get(1L) is not null, "The master did not execute the write.");

        await Eventually.HoldsAsync(() => waits.ArmedTimers == 1, "The write did not begin its wait for its application.");
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, name: 8));
        await relay.ChildEndedAsync();
        await child.FollowingTask!.WaitAsync(Bound);
        Assert.False(writing.IsCompleted);
        waits.Advance(ReplicationNodes.BeyondTheBound);
        waits.DeliverDueTimers();

        var exception = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, exception.Error);
        Assert.Equal(committed, exception.CommittedPosition);
        Assert.Null(child.Set<PieceSchema.Piece>().Get(1L));
    }

    [Fact]
    public async Task Child_that_stopped_following_refuses_a_write_with_Unavailable_and_the_master_changes_nothing()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var damaged = false;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != FrameKindEnum.Transaction || damaged)
            {
                return [frame];
            }

            damaged = true;
            return [frame.WithDamagedCheck()];
        });
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);

        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
        await relay.ChildEndedAsync();
        var position = master.Position;

        var exception = await Assert.ThrowsAsync<LatticeException>(async () => await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, name: 8)));

        Assert.Equal(LatticeErrorEnum.Unavailable, exception.Error);
        Assert.Equal(position, master.Position);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
    }
}
