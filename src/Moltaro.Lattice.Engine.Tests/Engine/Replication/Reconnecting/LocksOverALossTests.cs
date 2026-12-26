using Moltaro.Lattice.Access;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// The locks of a child whose connection is replaced: a return never gives a lost lock back, and LockLostToken stops a
// write that was given it from being sent under a later connection (ILatticeLockHandle, docs/decisions/advisory-locks.md).
public sealed class LocksOverALossTests
{
    [Fact]
    public async Task A_lost_lock_is_marked_before_the_child_tries_to_connect_again_and_the_return_does_not_give_it_back()
    {
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var handle = await child.Locks.AcquireExclusiveAsync(Team);
        var lost = handle.LockLostToken;
        var marked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Accepted = _ => marked.TrySetResult(lost.IsCancellationRequested);
        link.Cut();

        await ResumedAsync(child, link);
        Assert.True(await marked.Task.WaitAsync(Bound), "The child connected again before it marked the lost lock.");

        await using var next = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        Assert.Null(await child.Locks.TryAcquireExclusiveAsync(Team));
        await handle.DisposeAsync().AsTask().WaitAsync(Bound);
        Assert.False(next.LockLostToken.IsCancellationRequested);
        Assert.Null(await child.Locks.TryAcquireExclusiveAsync(Team));
    }

    // The write is begun under the lock and stands just before the queue of the child when the connection ends. It goes on
    // at each moment of the return, the last of them on the next connection.
    [Theory]
    [InlineData(ReturnPhaseEnum.Lost)]
    [InlineData(ReturnPhaseEnum.Pausing)]
    [InlineData(ReturnPhaseEnum.Asking)]
    [InlineData(ReturnPhaseEnum.Answered)]
    [InlineData(ReturnPhaseEnum.CatchingUp)]
    [InlineData(ReturnPhaseEnum.Back)]
    public async Task A_write_given_the_token_of_a_lost_lock_is_never_sent_on_a_later_connection(int moment)
    {
        using var queueing = new HeldEngineCallback();
        await using var nodes = await HeldReturn.OpenAsync((ReturnPhaseEnum)moment, (_, _) => queueing.Hold());
        await using var handle = await nodes.Child.Locks.AcquireExclusiveAsync(Team);
        var lost = handle.LockLostToken;
        var begunBefore = Task.Run(() => InsertAsync(nodes.Child, 3, lost));
        await queueing.ReachedAsync(begunBefore);

        var missed = await nodes.LoseAsync();
        Assert.True(lost.IsCancellationRequested);
        var begunAfter = InsertAsync(nodes.Child, 4, lost);
        queueing.Release();
        var pass = await nodes.ReturnAsync(missed);

        foreach (var write in new[] { begunBefore, begunAfter })
        {
            var ended = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Bound));
            Assert.Equal(lost, ended.CancellationToken);
        }

        // The one request of the next connection is that of a write without the token.
        var next = await InsertAsync(nodes.Child, 5);
        Assert.Single(pass.FromChild, frame => frame.Kind == FrameKindEnum.WriteRequest);
        Assert.Equal(next.Position, nodes.Master.Position);
        Assert.Equal([1, 2, 5], KeysOf(nodes.Master));
    }

    // A lock protects only the work of those that ask for it. Work that goes on after the loss without the token runs
    // beside the next holder, and a revision it read before finds what that holder changed.
    [Fact]
    public async Task A_write_begun_after_the_loss_without_the_token_runs_under_the_lock_of_the_next_holder_and_an_expected_revision_finds_its_change()
    {
        await using var master = await OpenMasterAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        await InsertAsync(master, 1);
        await InsertAsync(master, 2);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        await using var before = await child.Locks.AcquireExclusiveAsync(Team);
        var held = child.Set<PieceSchema.Piece>();
        Assert.True(held.TryGet(1L, out _, out var first));
        Assert.True(held.TryGet(2L, out _, out var second));

        link.Cut(refusing: true);
        await using var next = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        await pieces.ReplaceAsync(PieceSchema.Of(1, 20));
        link.Refusing = false;
        await ResumedAsync(child, link);

        await ErrorAsync(RenameAsync(1, first), LatticeErrorEnum.RevisionConflict);
        Assert.True((await RenameAsync(2, second).WaitAsync(Bound)).Changed);
        Assert.True((await InsertAsync(child, 3).WaitAsync(Bound)).Changed);
        Assert.Equal(20, pieces.Get(1L)!.Name.Length);
        Assert.False(next.LockLostToken.IsCancellationRequested);

        Task<LatticeWriteResult> RenameAsync(long key, LatticeRevision expected)
        {
            var update = held.CreateUpdate(key);
            update.Assign("Name", "changed");
            return update.CommitAsync(expected).AsTask();
        }
    }

    // The application has not reacted yet, or never will.
    [Fact]
    public async Task What_the_application_does_when_its_lock_is_lost_does_not_hold_up_the_return()
    {
        using var reacting = new HeldEngineCallback();
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        await using var handle = await child.Locks.AcquireExclusiveAsync(Team);
        handle.LockLostToken.Register(reacting.Hold);

        link.Cut();
        await reacting.ReachedAsync();
        await ResumedAsync(child, link);
        await using var again = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);

        Assert.False(reacting.HasContinued);
        reacting.Release();
    }
}
