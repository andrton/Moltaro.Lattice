using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.ReloadSchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// What becomes of the writes and the lock requests of a child that loads its database again: one that comes during the
// reload was not executed, one that was running ends with what happened, and nothing of before reaches the child after it.
public sealed class RequestsOverAReloadTests
{
    [Theory]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Swept)]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp)]
    [InlineData(ReloadMomentEnum.CaughtUp)]
    [InlineData(ReloadMomentEnum.Published)]
    public async Task Writes_and_lock_requests_made_during_a_reload_are_refused_at_once_and_not_executed_and_a_status_is_Unknown(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var child = nodes.Child;
        var notes = child.Set<Note>();
        var before = await WriteNoteAsync(child, 1).WaitAsync(Bound);
        var batch = child.CreateWriteBatch();
        batch.Insert(new Note { Id = 2 });
        var update = notes.CreateUpdate(1L);
        update.Assign("Text", "changed");
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);

        await ExpectRefusedAsync(() => notes.InsertAsync(new Note { Id = 3 }).AsTask());
        await ExpectRefusedAsync(() => child.Set("Note").UpsertAsync(new LatticeRecord(notes.EntityType) { ["Id"] = 4L, ["Text"] = "by name" }).AsTask());
        await ExpectRefusedAsync(() => notes.ReplaceAsync(new Note { Id = 1, Text = "replaced" }).AsTask());
        await ExpectRefusedAsync(() => notes.DeleteAsync(1L).AsTask());
        await ExpectRefusedAsync(() => batch.CommitAsync().AsTask());
        await ExpectRefusedAsync(() => update.CommitAsync().AsTask());
        await ExpectRefusedAsync(() => child.Locks.AcquireExclusiveAsync(Team).AsTask());
        await ExpectRefusedAsync(() => child.Locks.AcquireSharedAsync(Team).AsTask());
        await ExpectRefusedAsync(() => child.Locks.TryAcquireExclusiveAsync(Team).AsTask());
        var status = await child.GetOperationStatusAsync(before.OperationId).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Unknown, status.State);
        Assert.False(held.HasContinued);

        held.Release();
        await nodes.ReloadedAsync();
        await nodes.ExpectNotesAsync(nodes.Master, 1);
        Assert.Equal("note", nodes.Master.Set<Note>().Get(1L)!.Text);
        await using var free = await nodes.Master.Locks.TryAcquireExclusiveAsync(Team);
        Assert.NotNull(free);
        status = await child.GetOperationStatusAsync(before.OperationId).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
        Assert.Equal(before.Position, status.Result!.Value.Position);
    }

    // The load that begins is not served yet and can still be lost, so neither its history nor the one the child had decides.
    [Theory]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp)]
    [InlineData(ReloadMomentEnum.Published)]
    public async Task A_status_during_a_reload_from_a_master_of_another_history_is_Unknown_for_the_IDs_of_both(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var earlier = await WriteNoteAsync(nodes.Child, 1).WaitAsync(Bound);
        var next = await nodes.OpenMasterAsync(round: 7);
        var later = await WriteNoteAsync(next, 2).WaitAsync(Bound);
        using var held = nodes.HoldAt((ReloadMomentEnum)moment);
        nodes.TakeOver(next, round: 7);
        nodes.Link.Refusing = false;
        await nodes.ReachedAsync((ReloadMomentEnum)moment, held);

        await ExpectStatusAsync(nodes.Child, earlier, LatticeOperationStateEnum.Unknown);
        await ExpectStatusAsync(nodes.Child, later, LatticeOperationStateEnum.Unknown);
        Assert.False(held.HasContinued);

        held.Release();
        await nodes.ReloadedAsync();
        await ErrorAsync(nodes.Child.GetOperationStatusAsync(earlier.OperationId).AsTask(), LatticeErrorEnum.HistoryMismatch);
        await ExpectStatusAsync(nodes.Child, later, LatticeOperationStateEnum.Committed);
    }

    // The child had begun to load the other history when its connection broke, and then finds the master it had.
    [Fact]
    public async Task A_status_says_what_became_of_a_write_once_the_child_is_back_with_the_master_it_had_after_a_load_of_another_history_was_lost()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var first = nodes.Master;
        var written = await WriteNoteAsync(nodes.Child, 1).WaitAsync(Bound);
        var next = await nodes.OpenMasterAsync(round: 7);
        using var held = nodes.HoldAt(ReloadMomentEnum.Loading);
        nodes.TakeOver(next, round: 7);
        nodes.Link.Refusing = false;
        await nodes.ReachedAsync(ReloadMomentEnum.Loading, held);

        nodes.TakeOver(first, round: 1);
        held.Release();
        await nodes.UntilAsync(() => nodes.Child.State == LatticeDatabaseStateEnum.Connecting, nodes.Describe);
        await ExpectStatusAsync(nodes.Child, written, LatticeOperationStateEnum.Unknown);

        nodes.Link.Refusing = false;
        await nodes.ReloadedAsync();
        await ExpectStatusAsync(nodes.Child, written, LatticeOperationStateEnum.Committed);
    }

    // A batch is submitted once, whatever becomes of it. The application builds it anew.
    [Fact]
    public async Task A_batch_refused_during_a_reload_is_not_submitted_again_and_one_built_anew_commits_after_the_reload()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var refused = BatchOfTwo();
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        await ExpectRefusedAsync(() => refused.CommitAsync().AsTask());
        held.Release();
        await nodes.ReloadedAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => refused.CommitAsync().AsTask());
        await nodes.ExpectNotesAsync(nodes.Master);
        var written = await BatchOfTwo().CommitAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(nodes.Master.Position, written.Position);
        await nodes.ExpectNotesAsync(nodes.Master, 1, 2);
        await nodes.ExpectNotesAsync(nodes.Child, 1, 2);

        ILatticeWriteBatch BatchOfTwo()
        {
            var batch = nodes.Child.CreateWriteBatch();
            batch.Insert(new Note { Id = 1 });
            batch.Insert(new Note { Id = 2 });
            return batch;
        }
    }

    // The master has committed the write and said so; the change itself comes with the reload.
    [Fact]
    public async Task A_write_that_committed_before_the_loss_ends_with_its_result_once_the_reloaded_child_is_Ready()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var writing = await CommitWithoutItsChangeAsync(nodes);
        var committed = nodes.Master.Position;

        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Published);
        await nodes.OtherWorkAsync();
        Assert.False(writing.IsCompleted, "The write ended before its child could show it.");
        held.Release();

        var result = await writing.WaitAsync(Bound);
        Assert.True(result.Changed);
        Assert.Equal(committed, result.Position);
        await nodes.ReloadedAsync();
        await nodes.ExpectNotesAsync(nodes.Child, 1);
    }

    // It is committed where it was made, and the child will never show it: that is neither a refusal nor a success.
    [Fact]
    public async Task A_write_that_committed_in_another_history_ends_with_its_committed_position_when_the_child_reloads()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var writing = await CommitWithoutItsChangeAsync(nodes);
        var committed = nodes.Master.Position;
        var next = await nodes.OpenMasterAsync(round: 7);

        nodes.TakeOver(next, round: 7);
        nodes.Link.Refusing = false;
        await nodes.ReloadedAsync();

        var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Assert.Equal((LatticeErrorEnum.SynchronizationTimeout, committed), (failure.Error, failure.CommittedPosition));
        await nodes.ExpectNotesAsync(next);
        await ErrorAsync(nodes.Child.GetOperationStatusAsync(failure.OperationId!.Value).AsTask(), LatticeErrorEnum.HistoryMismatch);
    }

    [Fact]
    public async Task A_write_whose_reply_was_lost_ends_IndeterminateOutcome_and_is_there_once_after_the_reload_and_its_status_says_so()
    {
        LatticeOperationId submitted = default;
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { OperationSubmitting = id => submitted = id });
        nodes.Withhold(FrameKindEnum.WriteReply, FrameKindEnum.Transaction);
        var writing = WriteNoteAsync(nodes.Child, 1);
        await Eventually.HoldsAsync(() => nodes.Link.Passes[0].FromMaster.Any(frame => frame.Kind == FrameKindEnum.WriteReply), "The master did not answer the write.");
        var committed = nodes.Master.Position;

        await nodes.LoseTooMuchAsync();
        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        await nodes.ReloadedAsync();

        await nodes.ExpectNotesAsync(nodes.Child, 1);
        Assert.DoesNotContain(nodes.Link.Passes.Skip(1), pass => pass.FromChild.Any(frame => frame.Kind == FrameKindEnum.WriteRequest));
        var status = await nodes.Child.GetOperationStatusAsync(submitted).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
        Assert.Equal(committed, status.Result!.Value.Position);
    }

    // It stands just before the queue of the child from before the loss until the child has reloaded.
    [Fact]
    public async Task A_write_begun_before_the_loss_is_not_sent_after_the_reload()
    {
        HeldEngineCallback? next = null;
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup
        {
            BeforeWriteAdmission = (_, _) => Interlocked.Exchange(ref next, null)?.Hold(),
        });
        using var queueing = new HeldEngineCallback();
        Volatile.Write(ref next, queueing);
        var begun = Task.Run(() => WriteNoteAsync(nodes.Child, 1));
        await queueing.ReachedAsync(begun);

        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync();
        Assert.False(queueing.HasContinued);
        queueing.Release();

        await ErrorAsync(begun, LatticeErrorEnum.Unavailable);
        var own = await WriteNoteAsync(nodes.Child, 2).WaitAsync(Bound);
        Assert.Equal(own.Position, nodes.Master.Position);
        await nodes.ExpectNotesAsync(nodes.Master, 2);
        Assert.Single(nodes.Link.Passes[^1].FromChild, frame => frame.Kind == FrameKindEnum.WriteRequest);
    }

    // Its call stands in OperationSubmitting, with an ID of the history the child had, until the child has reloaded.
    [Fact]
    public async Task A_write_that_got_its_ID_before_a_reload_from_a_master_of_another_history_is_refused_and_not_executed()
    {
        using var submitting = new HeldEngineCallback();
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { OperationSubmitting = _ => submitting.Hold() });
        var begun = Task.Run(() => WriteNoteAsync(nodes.Child, 1));
        await submitting.ReachedAsync(begun);
        var next = await nodes.OpenMasterAsync(round: 7);

        nodes.TakeOver(next, round: 7);
        nodes.Link.Refusing = false;
        await nodes.ReloadedAsync();
        Assert.False(submitting.HasContinued);
        submitting.Release();

        await ErrorAsync(begun, LatticeErrorEnum.HistoryMismatch);
        await nodes.ExpectNotesAsync(next);
    }

    // The master takes no new write any more under an ID of the generation the child knew before the reload.
    [Fact]
    public async Task Writes_after_a_reload_are_taken_though_the_generation_of_the_IDs_given_before_it_has_closed()
    {
        var time = new ControlledTime();
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { MasterTime = time });
        var before = await WriteNoteAsync(nodes.Child, 1).WaitAsync(Bound);

        await nodes.LoseTooMuchAsync(back: false);
        time.Advance(3 * WriteCoordinator.GenerationDuration);
        nodes.Link.Refusing = false;
        await nodes.ReloadedAsync();

        var after = await WriteNoteAsync(nodes.Child, 2).WaitAsync(Bound);
        Assert.True(after.OperationId.Generation > before.OperationId.Generation);
        await nodes.ExpectNotesAsync(nodes.Child, 1, 2);
    }

    // The child held one lock and waited for another when it lost its master. Neither comes back: it asks for both again, and
    // the end of the old handle ends nothing of the new one.
    [Fact]
    public async Task A_lock_and_a_lock_request_of_before_the_reload_are_lost_and_do_not_touch_those_after_it()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var held = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var rival = await nodes.Master.Locks.AcquireExclusiveAsync("other").AsTask().WaitAsync(Bound);
        var asking = nodes.Child.Locks.AcquireExclusiveAsync("other").AsTask();
        await Eventually.HoldsAsync(() => nodes.Link.Passes[0].FromChild.Count(frame => frame.Kind == FrameKindEnum.LockRequest) == 2, "The child did not ask for the second lock.");

        await nodes.LoseTooMuchAsync();
        await ErrorAsync(asking, LatticeErrorEnum.Unavailable);
        await nodes.ReloadedAsync();
        Assert.True(held.LockLostToken.IsCancellationRequested);

        await using var again = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        await held.DisposeAsync().AsTask().WaitAsync(Bound);
        Assert.Null(await nodes.Master.Locks.TryAcquireExclusiveAsync(Team));
        Assert.False(again.LockLostToken.IsCancellationRequested);

        await rival.DisposeAsync();
        await using var free = await nodes.Master.Locks.AcquireExclusiveAsync("other").AsTask().WaitAsync(Bound);
        Assert.Null(await nodes.Child.Locks.TryAcquireExclusiveAsync("other").AsTask().WaitAsync(Bound));
    }

    private static async Task ExpectStatusAsync(EngineDatabase node, LatticeWriteResult written, LatticeOperationStateEnum state) =>
        Assert.Equal(state, (await node.GetOperationStatusAsync(written.OperationId).AsTask().WaitAsync(Bound)).State);

    // On a thread of its own: neither the call nor its task may wait.
    private static Task ExpectRefusedAsync(Func<Task> request) =>
        ErrorAsync(OwnThread.Run(() => request().GetAwaiter().GetResult()), LatticeErrorEnum.Unavailable);

    // A write through the child that has the reply of its master and waits for its change, which does not arrive.
    private static async Task<Task<LatticeWriteResult>> CommitWithoutItsChangeAsync(ReloadingNodes nodes)
    {
        nodes.Withhold(FrameKindEnum.Transaction);
        var writing = WriteNoteAsync(nodes.Child, 1);
        await Eventually.HoldsAsync(() => nodes.PositionTime.HasTimerDueIn(ReplicationNodes.BeyondTheBound) || writing.IsCompleted, "The write does not wait for its change.");
        Assert.False(writing.IsCompleted);
        return writing;
    }
}
