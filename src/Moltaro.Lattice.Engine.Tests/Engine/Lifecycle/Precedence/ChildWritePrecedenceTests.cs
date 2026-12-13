using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Replication.Forwarding.ForwardPayload;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;

// The precedence of the outcomes of a write through a child, by its stage.
// - At the call: cancelled (OperationCanceledException) over Closed (ObjectDisposedException) over Faulted
//   (Unavailable) over a session of another history (HistoryMismatch) over no master (Unavailable) over the
//   memory of the child (WriteRejected), which the call reads after the rest and then decides again: a
//   child that closes in between reports Closed.
// - On the master: a request the master cannot hold once it is Closed is answered as its close refuses a
//   write, Unavailable, not as a refusal of memory.
// - Queued, not taken by the sender: Closed, then Faulted, over cancelled over the loss of the master, each
//   end Unavailable, not executed. Whichever reaches the write first, its withdrawal by the token or the end
//   of its queue, reads the state of the child and the token, so the order of the two does not decide.
// - Taken by the sender: the token is no condition; the end of the connection decides. Not sent whole,
//   Unavailable; sent whole and not answered, IndeterminateOutcome; after the frame Closed of the master,
//   Unavailable, not executed.
// - Answered by the master: a refusal stays as it is. A committed write succeeds only if the child has
//   applied it within its budget and still serves at the decision, otherwise SynchronizationTimeout with
//   the committed position.
// A link holds what the child sends once a write of 32 MiB has begun (HeldChildLink), so that the sender is
// in the middle of it and a second write stays queued; or once a small write is sent whole, so that the
// master never has it. The persistence step of the master holds a write it has received whole
// (HeldPersistence), so that it has no reply, or so that a second insert of the same key waits behind it
// and is refused once the storage lets the first go. The close, the fault and the loss of the master are
// each held where the child has marked them and has not yet ended its queue (EngineTestInputs:
// AfterCloseStatePublication, BeforeFaultNotification, AfterMasterLost). The token's own callback waits
// behind one of the test (HeldCancellation) when the end has to reach the write first. A child whose memory
// refuses a write closes before the call is decided again (BeforeChildMemoryRefusalDecision). The master
// observes the frame of a request before it handles it (ObserveMasterRequestFrame), where the test leaves it
// no room and closes it, held once it is Closed.
public sealed class ChildWritePrecedenceTests
{
    private const int ThirtyTwoMebibytes = 32 * 1024 * 1024;

    // A limit whose free room a test can hold in one array (HeldInventory.LeaveAbout).
    private const long SmallMemoryLimit = 16L * InstanceBudget.Segment;

    [Fact]
    public async Task A_write_with_a_cancelled_token_reports_its_token_on_a_closed_child()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var pieces = child.Set<PieceSchema.Piece>();
        await child.CloseAsync().AsTask().WaitAsync(Bound);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var writing = pieces.InsertAsync(PieceSchema.Of(1, name: 8), cancellation.Token).AsTask();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
    }

    [Fact]
    public async Task A_write_on_a_child_that_faulted_and_then_closed_reports_ObjectDisposedException()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var pieces = child.Set<PieceSchema.Piece>();
        await FaultAsync(master, child, id: 1);
        await child.CloseAsync().AsTask().WaitAsync(Bound);

        var writing = pieces.InsertAsync(PieceSchema.Of(2, name: 8)).AsTask();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => writing.WaitAsync(Bound));
    }

    [Fact]
    public async Task A_write_with_a_session_of_another_history_reports_Unavailable_on_a_faulted_child()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var pieces = child.Set<PieceSchema.Piece>();
        var foreign = new LatticeSession(PositionOf(HistoryOf(child.Position) == 1 ? 2UL : 1UL, 1));
        await FaultAsync(master, child, id: 1);

        var writing = pieces.InsertAsync(PieceSchema.Of(2, name: 8), foreign).AsTask();

        var refused = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    [Fact]
    public async Task A_write_with_a_session_of_another_history_reports_HistoryMismatch_on_a_child_without_a_master()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var foreign = new LatticeSession(PositionOf(HistoryOf(child.Position) == 1 ? 2UL : 1UL, 1));
        await LoseMasterAsync(master);

        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8), foreign).AsTask();

        var refused = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.HistoryMismatch, refused.Error);
    }

    [Fact]
    public async Task A_write_on_a_child_without_a_master_and_without_memory_for_it_reports_Unavailable()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, SmallMemoryLimit), new EngineTestInputs());
        await LoseMasterAsync(master);

        // The follower may release its frame buffers after the master closes. Let it finish before sizing the array.
        await child.FollowingTask!.WaitAsync(Bound);
        using var full = HeldInventory.LeaveAbout(child, room: 0, out _);

        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();

        var refused = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    // The memory of the child refuses the estimate of the write after its decision at the call, and the child
    // closes before the call is decided again. A write through a child is not counted by the barrier of its
    // close, so the close completes there.
    [Fact]
    public async Task A_write_the_child_cannot_hold_reports_ObjectDisposedException_when_the_child_closes_before_the_refusal_is_decided()
    {
        EngineDatabase? closing = null;
        var closedThere = false;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, SmallMemoryLimit),
            new EngineTestInputs { BeforeChildMemoryRefusalDecision = () => closedThere = closing!.CloseAsync().AsTask().Wait(Bound) });
        closing = child;
        using var full = HeldInventory.LeaveAbout(child, room: 0, out _);

        var writing = OwnThread.Run(() => child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask()).Unwrap();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => writing.WaitAsync(Bound));
        Assert.True(closedThere);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }

    // The master has the request whole and has not handled it: the test leaves the master no room and
    // closes it, held once it is Closed, before it ends the connection. The estimate of the request is then
    // refused, and the master answers as its close refuses a write.
    [Fact]
    public async Task A_write_whose_request_the_master_cannot_hold_once_it_is_Closed_reports_Unavailable_and_not_a_refusal_of_memory()
    {
        using var held = new HeldEngineCallback();
        EngineDatabase? accepting = null;
        IDisposable? full = null;
        Task? closing = null;
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            ListenUri = MasterAndChild.Loopback,
            MemoryLimit = SmallMemoryLimit,
        }, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            AfterCloseStatePublication = held.Hold,
            ObserveMasterRequestFrame = receiver =>
            {
                if (closing is null)
                {
                    full = HeldInventory.LeaveAbout(accepting!, room: 0, out _);
                    closing = OwnThread.Run(() => accepting!.CloseAsync().AsTask()).Unwrap();
                    held.ReachedAsync(closing).GetAwaiter().GetResult();
                }
            },
        });
        accepting = master;
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();

        try
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.Null(refused.Limit);
            Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
            Assert.False(held.HasContinued);
        }
        finally
        {
            full?.Dispose();
            held.Release();

            if (closing is not null)
            {
                await closing.WaitAsync(Bound);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_close_before_admission_refuses_a_reserved_write_as_disposed_unless_cancelled(bool cancel) =>
        ExpectBeforeAdmissionAsync(EndEnum.Closed, cancel);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_fault_before_admission_refuses_a_reserved_write_as_unavailable_unless_cancelled(bool cancel) =>
        ExpectBeforeAdmissionAsync(EndEnum.Faulted, cancel);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Loss_before_admission_refuses_a_reserved_write_as_unavailable_unless_cancelled(bool cancel) =>
        ExpectBeforeAdmissionAsync(EndEnum.Lost, cancel);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_queued_write_ends_in_Unavailable_when_the_child_closes_whether_its_token_or_the_close_reaches_it_first(bool withdrawnFirst) =>
        ExpectQueuedWriteAsync(EndEnum.Closed, withdrawnFirst, expectsItsToken: false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_queued_write_ends_in_Unavailable_when_the_child_faults_whether_its_token_or_the_fault_reaches_it_first(bool withdrawnFirst) =>
        ExpectQueuedWriteAsync(EndEnum.Faulted, withdrawnFirst, expectsItsToken: false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_queued_write_ends_with_its_token_when_the_child_loses_its_master_whether_its_token_or_the_loss_reaches_it_first(bool withdrawnFirst) =>
        ExpectQueuedWriteAsync(EndEnum.Lost, withdrawnFirst, expectsItsToken: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Expiry_of_a_queued_write_observes_close_or_fault_before_the_cancelled_token(bool closing) =>
        ExpectQueuedWriteAsync(closing ? EndEnum.Closed : EndEnum.Faulted, withdrawnFirst: false, expectsItsToken: false, expire: true);

    [Fact]
    public async Task A_write_the_sender_has_taken_whose_token_is_cancelled_reports_Unavailable_when_its_connection_is_cut()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address);
        using var cancellation = new CancellationTokenSource();
        await link.HoldOnceAcknowledgedAsync();

        var taken = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes), cancellation.Token).AsTask();
        await link.HeldAsync();
        await cancellation.CancelAsync();
        link.Cut();

        var refused = await Assert.ThrowsAsync<LatticeException>(() => taken.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    [Fact]
    public async Task A_write_sent_whole_and_not_answered_whose_token_is_cancelled_reports_IndeterminateOutcome_when_the_child_closes()
    {
        var storage = new HeldPersistence(holding: false);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Persistence = storage });

        try
        {
            await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
            using var cancellation = new CancellationTokenSource();

            storage.Hold();
            var sent = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8), cancellation.Token).AsTask();
            await storage.NextAsync();
            await cancellation.CancelAsync();
            Assert.False(sent.IsCompleted);

            await child.CloseAsync().AsTask().WaitAsync(Bound);

            var unknown = await Assert.ThrowsAsync<LatticeException>(() => sent.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, unknown.Error);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task A_write_sent_whole_whose_token_is_cancelled_reports_Unavailable_when_the_frame_Closed_of_its_master_arrives()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address);
        using var cancellation = new CancellationTokenSource();
        await link.HoldOnceAcknowledgedAsync();

        var sent = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8), cancellation.Token).AsTask();
        await Eventually.HoldsAsync(
            () => link.FromChild.Any(frame => frame.Kind == FrameKindEnum.WriteRequest && frame.EndsABody),
            "The child did not send the whole write.");
        await cancellation.CancelAsync();
        Assert.False(sent.IsCompleted);
        var closing = OwnThread.Run(() => master.CloseAsync().AsTask()).Unwrap();

        try
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => sent.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        }
        finally
        {
            link.Release();
            await closing.WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task An_answered_write_the_child_applies_after_Closed_ends_in_SynchronizationTimeout_with_its_committed_position()
    {
        var timerArmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new ControlledTime(afterFirstTimer: timerArmed.SetResult);
        using var notification = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            PositionWaitTime = time,
            AfterCloseStatePublication = notification.Hold,
        });
        using var publication = HeldPublication.Arm(child, PublicationPointEnum.BeforePosition);

        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
        await publication.ReachedAsync();

        // The wait for the application arms its timer only once the reply of the master has come.
        await timerArmed.Task.WaitAsync(Bound);
        var committed = master.Position;
        var closing = OwnThread.Run(() => child.CloseAsync().AsTask()).Unwrap();

        try
        {
            await notification.ReachedAsync(closing);
            Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
            Assert.False(writing.IsCompleted);

            publication.Release();

            var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
            Assert.Equal(committed, failure.CommittedPosition);
            Assert.False(notification.HasContinued);
        }
        finally
        {
            publication.Release();
            notification.Release();
            await closing.WaitAsync(Bound);
        }
    }

    // Only Closed is stated against a refusal. The follower, the one task that receives the replies of a
    // child, is also the one that marks its fault and its loss of the master, and it stops following when
    // it does; a master sends its replies before its frame Closed.
    [Fact]
    public async Task A_refusal_of_the_master_that_arrives_after_the_child_closed_reaches_its_caller_as_it_is()
    {
        var storage = new HeldPersistence(holding: false);
        using var notification = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Persistence = storage });

        try
        {
            await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
            {
                AfterCloseStatePublication = notification.Hold,
            });
            var pieces = child.Set<PieceSchema.Piece>();

            storage.Hold();
            var first = pieces.InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
            await storage.NextAsync();
            var second = pieces.InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
            await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == 2, "The master did not admit the second insert behind the first.");
            var closing = OwnThread.Run(() => child.CloseAsync().AsTask()).Unwrap();

            try
            {
                await notification.ReachedAsync(closing);
                Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
                Assert.False(second.IsCompleted);

                storage.ReleaseAll();

                var refused = await Assert.ThrowsAsync<LatticeException>(() => second.WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.DuplicateKey, refused.Error);
                Assert.False(notification.HasContinued);
            }
            finally
            {
                storage.ReleaseAll();
                notification.Release();
                await closing.WaitAsync(Bound);
                await Record.ExceptionAsync(() => first.WaitAsync(Bound));
            }
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    // The child has charged the second request but has not registered its token. Keep
    // the sender busy and hold the end at its mark, before teardown can refuse the call.
    private static async Task ExpectBeforeAdmissionAsync(EndEnum end, bool cancel)
    {
        using var admission = new HeldEngineCallback();
        using var marked = new HeldEngineCallback();
        ChildSender? sender = null;
        var inputs = HoldEnd(end, marked, (queue, _) =>
        {
            if (sender is null)
            {
                sender = queue;
                return;
            }

            admission.Hold();
        });
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, inputs);
        var pieces = child.Set<PieceSchema.Piece>();
        await link.HoldOnceAcknowledgedAsync();
        using var late = new CancellationTokenSource();
        var taken = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes), late.Token).AsTask();
        await link.HeldAsync();
        using var cancellation = new CancellationTokenSource();
        using var publication = end == EndEnum.Faulted ? HeldPublication.Arm(child, PublicationPointEnum.BeforePosition) : null;
        var submitting = OwnThread.Run(() => pieces.InsertAsync(PieceSchema.Of(2, name: 8), cancellation.Token).AsTask());
        await admission.ReachedAsync(submitting);

        // A master's Closed frame ends pending sends before the loss notification.
        // Check the effect of the late token while the connection is still live.
        await late.CancelAsync();
        Assert.False(taken.IsCompleted);
        var ending = Begin(end, master, child, publication);
        try
        {
            await marked.ReachedAsync();
            if (cancel)
            {
                await cancellation.CancelAsync();
            }

            Assert.False(admission.HasContinued);
            admission.Release();
            var writing = await submitting.WaitAsync(Bound);
            Assert.Equal(0, sender!.QueuedCount);
            if (cancel)
            {
                var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
                Assert.Equal(cancellation.Token, cancelled.CancellationToken);
            }
            else if (end == EndEnum.Closed)
            {
                await Assert.ThrowsAsync<ObjectDisposedException>(() => writing.WaitAsync(Bound));
            }
            else
            {
                var refused = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            }

            Assert.False(marked.HasContinued);
        }
        finally
        {
            admission.Release();
            marked.Release();
            publication?.Release();
            await Record.ExceptionAsync(() => taken.WaitAsync(Bound));
            link.Release();
            await ending.WaitAsync(Bound);
        }

        var stopped = await Assert.ThrowsAsync<LatticeException>(() => taken.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, stopped.Error);
    }

    private static EngineTestInputs HoldEnd(EndEnum end, HeldEngineCallback held, Action<ChildSender, ForwardedCall>? beforeAdmission = null,
        ControlledTime? time = null, HeldEngineCallback? admission = null) =>
        new()
        {
            BeforeChildSendAdmission = admission is null ? null : HeldChildLink.HoldAfterFirstSend(admission),
            DeliveryTime = time,
            BeforeChildWriteAdmission = beforeAdmission,
            AfterCloseStatePublication = end == EndEnum.Closed ? held.Hold : null,
            BeforeFaultNotification = end == EndEnum.Faulted ? held.Hold : null,
            AfterMasterLost = end == EndEnum.Lost ? held.Hold : null,
        };

    // A write of 32 MiB that the sender has taken and holds in the middle, and behind it a second write
    // with a token, queued. The end given is brought about and held where the child has marked it; then
    // the token is cancelled and its withdrawal reaches the queued write first, or the token is cancelled
    // with its withdrawal held, and the end, let go, reaches the write first.
    private static async Task ExpectQueuedWriteAsync(EndEnum end, bool withdrawnFirst, bool expectsItsToken, bool expire = false)
    {
        using var held = new HeldEngineCallback();
        var time = expire ? new ControlledTime() : null;
        // Closed can stop the next send even while the follower holds the loss
        // notification. Keep the sender from draining the queue before cancellation.
        using var admission = expire || end == EndEnum.Lost ? new HeldEngineCallback() : null;
        var inputs = HoldEnd(end, held, time: time, admission: admission);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, inputs);
        var pieces = child.Set<PieceSchema.Piece>();
        using var cancellation = new CancellationTokenSource();
        using var publication = end == EndEnum.Faulted ? HeldPublication.Arm(child, PublicationPointEnum.BeforePosition) : null;
        await link.HoldOnceAcknowledgedAsync();

        var taken = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: ThirtyTwoMebibytes)).AsTask();
        await link.HeldAsync();
        if (admission is not null)
        {
            await admission.ReachedAsync(taken);
        }

        var queued = pieces.InsertAsync(PieceSchema.Of(2, name: 8), cancellation.Token).AsTask();
        var ending = Begin(end, master, child, publication);
        HeldCancellation? notification = null;
        Exception? outcome;

        try
        {
            await held.ReachedAsync();
            Assert.False(queued.IsCompleted);

            if (withdrawnFirst)
            {
                await cancellation.CancelAsync();
                outcome = await Record.ExceptionAsync(() => queued.WaitAsync(Bound));
                Assert.False(held.HasContinued);
            }
            else
            {
                notification = new HeldCancellation(cancellation.Token);
                var cancelling = cancellation.CancelAsync();
                await notification.ReachedAsync();

                if (time is null)
                {
                    held.Release();
                }
                else
                {
                    time.Advance(TimeSpan.FromSeconds(30));
                    Assert.Equal(1, time.DeliverDueTimers());
                    Assert.False(admission!.HasContinued);
                }

                outcome = await Record.ExceptionAsync(() => queued.WaitAsync(Bound));
                Assert.False(cancelling.IsCompleted);
                if (expire)
                {
                    Assert.False(held.HasContinued);
                }

                notification.Release();
                await cancelling.WaitAsync(Bound);
            }

            if (end == EndEnum.Lost)
            {
                Assert.False(admission!.HasContinued);
            }
        }
        finally
        {
            admission?.Release();
            notification?.Dispose();
            held.Release();
            publication?.Release();
            link.Release();
            await ending.WaitAsync(Bound);
            await Record.ExceptionAsync(() => taken.WaitAsync(Bound));
        }

        if (expectsItsToken)
        {
            var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(outcome);
            Assert.Equal(cancellation.Token, cancelled.CancellationToken);
        }
        else
        {
            var refused = Assert.IsType<LatticeException>(outcome);
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        }
    }

    // Brings about the end given, on threads other than the test's: the close of the child; a transaction
    // of the master whose publication on the child fails; or the close of the master. Its task completes
    // once that has run its course.
    private static Task Begin(EndEnum end, EngineDatabase master, EngineDatabase child, HeldPublication? publication) => end switch
    {
        EndEnum.Closed => OwnThread.Run(() => child.CloseAsync().AsTask()).Unwrap(),
        EndEnum.Faulted => FailPublicationAsync(master, publication!),
        _ => OwnThread.Run(() => master.CloseAsync().AsTask()).Unwrap(),
    };

    private static async Task FailPublicationAsync(EngineDatabase master, HeldPublication publication)
    {
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, name: 8));
        await publication.ReachedAsync();
        publication.Fail();
    }

    // Faults the child: the publication of a transaction of the master fails on it, and the test waits
    // until the child has marked the fault (the place AfterFault).
    private static async Task FaultAsync(EngineDatabase master, EngineDatabase child, long id)
    {
        using var publication = HeldPublication.Arm(child, PublicationPointEnum.BeforePosition);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(id, name: 8));
        await publication.ReachedAsync();
        using var fault = HeldPublication.Arm(child, PublicationPointEnum.AfterFault);

        publication.Fail();
        await fault.ReachedAsync();

        Assert.Equal(LatticeDatabaseStateEnum.Faulted, child.State);
    }

    // The master closes. The close of a master waits for its child to end the connection, which the child
    // does only once it has marked itself without a master.
    private static Task LoseMasterAsync(EngineDatabase master) =>
        master.CloseAsync().AsTask().WaitAsync(Bound);

    private enum EndEnum
    {
        Closed,
        Faulted,
        Lost,
    }
}
