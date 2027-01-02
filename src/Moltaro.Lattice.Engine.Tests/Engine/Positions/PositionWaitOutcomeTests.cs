using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.Batches.BatchSchema;
using static Moltaro.Lattice.Engine.Tests.Replication.Forwarding.ForwardPayload;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Positions;

// A position wait reports its own outcome without changing publication of a write, including
// a confirmed master write that a child applies late (docs/decisions/session-consistency.md).
public sealed class PositionWaitOutcomeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_requested_before_publication_ends_only_its_wait_even_while_notification_is_delayed(bool cancelAsynchronously)
    {
        await using var master = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = BatchSchema.Schema,
        });
        await master.OpenAsync();

        var initial = master.Position;
        var target = PositionOf(HistoryOf(initial), PositionSequence.Of(initial) + 1);
        using var cancellation = new CancellationTokenSource();
        var cancelledWait = master.WaitForPositionAsync(target, ReplicationNodes.BeyondTheBound, cancellation.Token).AsTask();
        var otherWait = master.WaitForPositionAsync(target, ReplicationNodes.BeyondTheBound).AsTask();
        Assert.False(cancelledWait.IsCompleted);
        Assert.False(otherWait.IsCompleted);

        using var notification = new HeldCancellation(cancellation.Token);
        var cancelling = cancelAsynchronously ? cancellation.CancelAsync() : OwnThread.Run(cancellation.Cancel);

        try
        {
            await notification.ReachedAsync();
            Assert.True(cancellation.IsCancellationRequested);
            Assert.Equal(initial, master.Position);

            var batch = master.CreateWriteBatch();
            batch.Insert(Of(1, "first", group: 1));
            batch.Insert(Of(2, "second", group: 1));
            var committed = await batch.CommitAsync().AsTask().WaitAsync(Bound);

            await otherWait.WaitAsync(Bound);
            Assert.Equal(target, committed.Position);
            Assert.Equal(target, master.Position);
            Assert.Equal("first", master.Set<Item>().Get(1L)?.Tag);
            Assert.Equal("second", master.Set<Item>().Get(2L)?.Tag);

            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait.WaitAsync(Bound));
            Assert.Equal(cancellation.Token, cancelled.CancellationToken);
            Assert.False(cancelling.IsCompleted);
        }
        finally
        {
            notification.Release();
            await cancelling.WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task Cancellation_requested_before_the_deadline_ends_its_wait_when_the_timer_runs_before_publication()
    {
        var time = new ControlledTime();
        await using var master = await EngineMaster.OpenAsync(BatchSchema.Schema, new EngineTestInputs { PositionWaitTime = time });
        var deadline = TimeSpan.FromSeconds(1);
        var initial = master.Position;
        var target = PositionOf(HistoryOf(initial), PositionSequence.Of(initial) + 1);
        using var cancellation = new CancellationTokenSource();
        var cancelledWait = master.WaitForPositionAsync(target, deadline, cancellation.Token).AsTask();
        var otherWait = master.WaitForPositionAsync(target, deadline).AsTask();
        Assert.False(cancelledWait.IsCompleted);
        Assert.False(otherWait.IsCompleted);

        using var notification = new HeldCancellation(cancellation.Token);
        var cancelling = cancellation.CancelAsync();

        try
        {
            await notification.ReachedAsync();
            Assert.True(cancellation.IsCancellationRequested);
            Assert.Equal(initial, master.Position);

            time.Advance(deadline + Tick);
            time.DeliverDueTimers();

            var timedOut = await Assert.ThrowsAsync<LatticeException>(() => otherWait.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, timedOut.Error);
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait.WaitAsync(Bound));
            Assert.Equal(cancellation.Token, cancelled.CancellationToken);
            Assert.Equal(initial, master.Position);

            var committed = await master.Set<Item>().InsertAsync(Of(1, "late", group: 1)).AsTask().WaitAsync(Bound);
            Assert.Equal(target, committed.Position);
            await master.WaitForPositionAsync(target, deadline).AsTask().WaitAsync(Bound);
            Assert.Equal("late", master.Set<Item>().Get(1L)?.Tag);
            Assert.False(cancelling.IsCompleted);
        }
        finally
        {
            notification.Release();
            await cancelling.WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task Confirmed_forwarded_write_reports_SynchronizationTimeout_with_its_committed_position_when_the_timer_resumes_it_after_Closed()
    {
        var deadline = TimeSpan.FromSeconds(1);
        var timerArmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new ControlledTime(afterFirstTimer: timerArmed.SetResult);
        using var notification = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(BatchSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await master.Set<Item>().InsertAsync(Of(2, "already applied", group: 1)).AsTask().WaitAsync(Bound);

        var childOptions = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri!,
            SynchronizationTimeout = deadline,
        };
        await using var child = await ReplicationNodes.OpenChildAsync(childOptions, new EngineTestInputs
        {
            PositionWaitTime = time,
            AfterCloseStatePublication = notification.Hold,
        });
        var initial = child.Position;
        var items = child.Set<Item>();
        Assert.Equal("already applied", items.Get(2L)?.Tag);

        using var publication = HeldPublication.Arm(child, PublicationPointEnum.BeforePosition);

        var writing = items.InsertAsync(Of(1, "forwarded", group: 1)).AsTask();
        await publication.ReachedAsync();
        // The forwarding wait arms its timer only after receiving the master's reply.
        await timerArmed.Task.WaitAsync(Bound);
        var committed = master.Position;
        Assert.NotEqual(initial, committed);
        Assert.Equal(initial, child.Position);
        Assert.False(writing.IsCompleted);

        var closing = OwnThread.Run(() => child.CloseAsync().AsTask());
        try
        {
            await notification.ReachedAsync();
            Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
            Assert.False(writing.IsCompleted);

            time.Advance(deadline);
            time.DeliverDueTimers();

            var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.False(notification.HasContinued);
            Assert.False(publication.HasContinued);
            Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
            Assert.Equal(committed, failure.CommittedPosition);
            Assert.Throws<ObjectDisposedException>(() => items.Get(2L));
        }
        finally
        {
            publication.Release();
            notification.Release();
            await closing.WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task Forwarded_write_reports_its_missed_application_deadline_after_the_child_has_applied_it()
    {
        var deadline = TimeSpan.FromSeconds(1);
        var timerArmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new ControlledTime(afterFirstTimer: timerArmed.SetResult);
        await using var master = await ReplicationNodes.OpenMasterAsync(BatchSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var childOptions = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri!,
            SynchronizationTimeout = deadline,
        };
        await using var child = await ReplicationNodes.OpenChildAsync(childOptions, new EngineTestInputs { PositionWaitTime = time });
        var initial = child.Position;
        using var published = HeldPublication.Arm(child, PublicationPointEnum.AfterPosition);
        using var suspension = child.SuspendApplying();

        var writing = child.Set<Item>().InsertAsync(Of(1, "forwarded", group: 1)).AsTask();
        await timerArmed.Task.WaitAsync(Bound);
        var committed = master.Position;
        Assert.NotEqual(initial, committed);
        Assert.Equal(initial, child.Position);

        time.Advance(deadline + Tick);
        suspension.Dispose();
        await published.ReachedAsync();
        Assert.Equal(committed, child.Position);
        Assert.Equal("forwarded", child.Set<Item>().Get(1L)?.Tag);
        Assert.False(writing.IsCompleted);

        time.DeliverDueTimers();
        var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
        Assert.Equal(committed, failure.CommittedPosition);
        Assert.Contains("deadline", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("has not applied", failure.Message, StringComparison.OrdinalIgnoreCase);
    }
}
