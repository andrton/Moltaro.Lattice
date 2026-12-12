using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Engine.Positions;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// Cancellation of a write through a child (the remarks of ILatticeSet<TEntity>;
// docs/decisions/mutation-commands.md, "Cancellation at the commit boundary"): until the sender of the
// child takes the write, a cancellation withdraws it, and it is never executed; once the sender has taken
// it, its first frame begun, a cancellation does not withdraw it, and the call returns the real outcome. A
// link holds what the child sends (HeldChildLink) once a write of 32 MiB has begun, so that the sender is
// in the middle of it and a second write waits behind it; the link then lets everything through. The child
// waits beyond the bound for its writes to be applied (ReplicationNodes.ChildWaitingBeyondTheBound): how
// long the write of 32 MiB takes to come back on a busy machine is not what the tests state. A wait for it
// that the bound ends says where the child was and what the system had left (ApplicationWait).
public sealed class CancellationTests
{
    private const int ThirtyTwoMebibytes = 32 * 1024 * 1024;
    internal const string PendingWithdrawal = "The child sender does not yet order admission, withdrawal and take together.";

    [Fact(Skip = PendingWithdrawal)]
    public async Task Cancellation_before_registration_returns_the_charge_without_queuing_on_a_healthy_connection()
    {
        using var cancellation = new CancellationTokenSource();
        ChildSender? sender = null;
        var cancel = false;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(link.Address),
            new EngineTestInputs
            {
                DisableBackgroundMaintenance = true,
                BeforeChildWriteAdmission = (queue, _) =>
                {
                    if (cancel)
                    {
                        sender = queue;
                        cancellation.Cancel();
                    }
                },
            });
        var pieces = child.Set<PieceSchema.Piece>();
        await link.HoldOnceAcknowledgedAsync();
        var taken = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes)).AsTask();
        await link.HeldAsync();
        var baseline = child.Budget.Charged;

        cancel = true;
        var writing = pieces.InsertAsync(PieceSchema.Of(2, name: 8), cancellation.Token).AsTask();
        cancel = false;
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
        Assert.False(taken.IsCompleted);
        Assert.Equal(baseline, child.Budget.Charged);
        Assert.Equal(0, sender!.QueuedCount);

        var fence = pieces.InsertAsync(PieceSchema.Of(3, name: 8)).AsTask();
        link.Release();
        await ApplicationWait.WithCaptureAsync(taken.WaitAsync(Bound), child);
        await fence.WaitAsync(Bound);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
    }

    [Fact(Skip = PendingWithdrawal)]
    public async Task The_sender_skips_a_cancelled_write_even_while_its_notification_is_held()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(link.Address), new EngineTestInputs());
        var pieces = child.Set<PieceSchema.Piece>();
        await link.HoldOnceAcknowledgedAsync();
        var taken = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes)).AsTask();
        await link.HeldAsync();

        using var cancellation = new CancellationTokenSource();
        var session = new LatticeSession(child.Position);
        var waiting = pieces.InsertAsync(PieceSchema.Of(2, name: 8), session, cancellation.Token).AsTask();
        var previous = session.MinPosition;
        using var held = new HeldCancellation(cancellation.Token);
        var cancelling = cancellation.CancelAsync();
        try
        {
            await held.ReachedAsync();
            var fence = pieces.InsertAsync(PieceSchema.Of(3, name: 8)).AsTask();
            link.Release();
            await ApplicationWait.WithCaptureAsync(taken.WaitAsync(Bound), child);
            await fence.WaitAsync(Bound);
            Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
            Assert.Equal(cancellation.Token, cancelled.CancellationToken);
            Assert.Equal(previous, session.MinPosition);
            Assert.False(cancelling.IsCompleted);
        }
        finally
        {
            held.Release();
            await cancelling.WaitAsync(Bound);
        }
    }

    [Fact(Skip = PendingWithdrawal)]
    public async Task The_sender_observes_close_before_cancellation_when_both_notifications_are_held()
    {
        using var closed = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(link.Address),
            new EngineTestInputs { AfterCloseStatePublication = closed.Hold });
        var pieces = child.Set<PieceSchema.Piece>();
        await link.HoldOnceAcknowledgedAsync();
        var taken = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes)).AsTask();
        await link.HeldAsync();
        using var cancellation = new CancellationTokenSource();
        var queued = pieces.InsertAsync(PieceSchema.Of(2, name: 8), cancellation.Token).AsTask();
        using var notification = new HeldCancellation(cancellation.Token);
        var cancelling = cancellation.CancelAsync();
        await notification.ReachedAsync();
        var closing = OwnThread.Run(() => child.CloseAsync().AsTask()).Unwrap();
        try
        {
            await closed.ReachedAsync(closing);
            Assert.False(queued.IsCompleted);
            link.Release();

            var refused = await Assert.ThrowsAsync<LatticeException>(() => queued.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.False(closed.HasContinued);
            Assert.False(cancelling.IsCompleted);
        }
        finally
        {
            closed.Release();
            notification.Release();
            await Task.WhenAll(closing, cancelling).WaitAsync(Bound);
            await Record.ExceptionAsync(() => taken.WaitAsync(Bound));
        }

        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
    }

    [Fact(Skip = PendingWithdrawal)]
    public async Task Removing_the_head_middle_and_tail_keeps_survivors_in_order_and_leaves_room_to_append()
    {
        ChildSender? sender = null;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(link.Address),
            new EngineTestInputs { BeforeChildWriteAdmission = (queue, _) => sender = queue });
        var pieces = child.Set<PieceSchema.Piece>();
        await link.HoldOnceAcknowledgedAsync();
        var taken = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes)).AsTask();
        await link.HeldAsync();
        Assert.Equal(0, sender!.QueuedCount);

        using var cancellation = new CancellationTokenSource();
        var head = pieces.InsertAsync(PieceSchema.Of(2, name: 8), cancellation.Token).AsTask();
        var insert = pieces.InsertAsync(PieceSchema.Of(3, name: 8)).AsTask();
        var middle = pieces.InsertAsync(PieceSchema.Of(4, name: 8), cancellation.Token).AsTask();
        var update = pieces.CreateUpdate(3L);
        var changed = update.Assign("Name", "new");
        var commit = update.CommitAsync().AsTask();
        var tail = pieces.InsertAsync(PieceSchema.Of(5, name: 8), cancellation.Token).AsTask();
        Assert.Equal(5, sender.QueuedCount);

        await cancellation.CancelAsync();
        foreach (var removed in new[] { head, middle, tail })
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => removed.WaitAsync(Bound));
            Assert.Equal(cancellation.Token, cancelled.CancellationToken);
        }

        Assert.Equal(2, sender.QueuedCount);
        var session = new LatticeSession();
        var batch = child.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(6, name: 8));
        var fence = batch.CommitAsync(session).AsTask();
        Assert.Equal(3, sender.QueuedCount);
        link.Release();
        await ApplicationWait.WithCaptureAsync(taken.WaitAsync(Bound), child);
        var inserted = await insert.WaitAsync(Bound);
        var updated = await commit.WaitAsync(Bound);
        var last = await fence.WaitAsync(Bound);
        Assert.True(inserted.Position.Sequence < updated.Position.Sequence);
        Assert.True(updated.Position.Sequence < last.Position.Sequence);
        Assert.True(changed.Changed);
        Assert.Equal(last.Position, session.MinPosition);
        Assert.Equal(last.Position, child.Position);
        Assert.Equal(last.Position, master.Position);
        Assert.Equal("new", pieces.Get(3L)?.Name);
        var source = master.Set<PieceSchema.Piece>();
        Assert.Equal("new", source.Get(3L)?.Name);
        Assert.Null(source.Get(2L));
        Assert.Null(source.Get(4L));
        Assert.Null(source.Get(5L));
        Assert.Equal(0, sender.QueuedCount);
    }

    [Fact]
    public async Task Write_the_sender_has_not_taken_is_withdrawn_by_its_cancellation_and_never_executed()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(link.Address), new EngineTestInputs());
        var pieces = child.Set<PieceSchema.Piece>();
        using var cancellation = new CancellationTokenSource();
        await link.HoldOnceAcknowledgedAsync();

        var taken = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes)).AsTask();
        await link.HeldAsync();
        var waiting = pieces.InsertAsync(PieceSchema.Of(2, name: 8), cancellation.Token).AsTask();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        Assert.False(taken.IsCompleted, "The write the sender had taken completed while the link held it.");

        link.Release();
        await ApplicationWait.WithCaptureAsync(taken.WaitAsync(Bound), child);

        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
    }

    [Fact]
    public async Task Write_the_sender_has_taken_is_not_withdrawn_by_a_cancellation_and_returns_its_real_outcome()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(link.Address), new EngineTestInputs());
        using var cancellation = new CancellationTokenSource();
        await link.HoldOnceAcknowledgedAsync();

        var taken = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes), cancellation.Token).AsTask();
        await link.HeldAsync();
        await cancellation.CancelAsync();

        link.Release();
        var written = await ApplicationWait.WithCaptureAsync(taken.WaitAsync(Bound), child);

        Assert.True(written.Changed);
        Assert.Equal(ThirtyTwoMebibytes, child.Set<PieceSchema.Piece>().Get(1L)?.Data?.Length);
    }
}
