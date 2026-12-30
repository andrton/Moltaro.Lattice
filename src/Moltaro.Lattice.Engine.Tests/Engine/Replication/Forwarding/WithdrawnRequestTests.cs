using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A request that no longer counts against memory must be collectible while its
// sender and token source both live. Keep only weak observations past submission.
public sealed class WithdrawnRequestTests
{
    private readonly List<WeakReference> _watched = [];
    private ChildSender? _sender;

    // The first timer of the forwarded writes is created after registration and body reservation; the open
    // and the Applied sent before the write have made theirs on the same clock. The link sees that Applied
    // before the child's sender disarms the timer of its send, so the test waits for that first.
    // Failed admission must undo both before the connection itself ends.
    [Fact]
    public async Task Failure_to_create_the_first_timer_leaves_no_request_to_release_again_on_loss()
    {
        var injected = new InvalidOperationException("The timer could not be created.");
        var time = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            DeliveryTime = time,
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildWriteAdmission = Watch,
        });
        await link.HoldOnceAcknowledgedAsync();
        await Eventually.HoldsAsync(() => time.ArmedTimers == 0, "The child did not end the send of its Applied.");
        time.OnNextTimer(() => throw injected);
        var idle = ExpectAtRest(child, allocator).Charged;
        using var token = new CancellationTokenSource();
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8, data: 8192), token.Token).AsTask();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => writing.WaitAsync(Bound));
        Assert.Same(injected, failure);
        Assert.Equal(idle, child.Budget.Charged);
        Assert.Equal(0, time.ArmedTimers);
        Assert.Equal(3, _watched.Count);
        ExpectReleased();

        link.Cut();
        await child.FollowingTask!.WaitAsync(Bound);
        await Eventually.HoldsAsync(() => time.HasTimerDueIn(new LatticeDatabaseOptions().ShortestReconnectPause),
            "The child does not pause between two attempts to come back.");
        ExpectAtRest(child, allocator);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
        GC.KeepAlive(writing);
        GC.KeepAlive(token);
    }

    [Fact]
    public async Task Cancelled_updates_and_batches_release_their_requests_and_operands_while_the_sender_is_blocked()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(link.Address),
            new EngineTestInputs { BeforeChildWriteAdmission = Watch, DisableBackgroundMaintenance = true });
        await link.HoldOnceAcknowledgedAsync();
        var taken = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8, data: 32 * 1024 * 1024)).AsTask();
        await link.HeldAsync();
        _watched.Clear();
        var baseline = child.Budget.Charged;
        using var singles = new CancellationTokenSource();
        using var batches = new CancellationTokenSource();

        await CancelGroupAsync(child, singles, inBatch: false);
        Assert.Equal(baseline, child.Budget.Charged);
        await CancelGroupAsync(child, batches, inBatch: true);
        Assert.Equal(baseline, child.Budget.Charged);
        Assert.Equal(2 * 8 * 4, _watched.Count);
        ExpectReleased();
        Assert.False(taken.IsCompleted);

        link.Release();
        await ApplicationWait.WithCaptureAsync(taken.WaitAsync(Bound), child);
        Assert.Equal(8, master.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_refused_by_an_ended_sender_honours_prior_cancellation_and_leaves_no_registration(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        EngineDatabase? closing = null;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            BeforeChildWriteAdmission = (sender, call) =>
            {
                Watch(sender, call);
                closing!.CloseAsync().AsTask().WaitAsync(Bound).GetAwaiter().GetResult();
                if (cancel)
                {
                    cancellation.Cancel();
                }
            },
        });
        closing = child;
        await ExpectRefusedAsync(child, cancel, cancellation.Token);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        Assert.Equal(3, _watched.Count);
        ExpectReleased();
        Assert.Equal(cancel, cancellation.IsCancellationRequested);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
    }

    // Hold one caller inside completion. Its task could otherwise let go of the
    // request and the callbacks on the same token before we observe their lifetime.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_held_caller_continuation_does_not_keep_cancelled_requests_alive(bool keepRegistration)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(link.Address),
            new EngineTestInputs { BeforeChildWriteAdmission = Watch, DisableBackgroundMaintenance = true });
        await link.HoldOnceAcknowledgedAsync();
        var pieces = child.Set<PieceSchema.Piece>();
        var taken = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: 32 * 1024 * 1024)).AsTask();
        await link.HeldAsync();
        _watched.Clear();
        using var cancellation = new CancellationTokenSource();
        using var hold = new HeldEngineCallback();
        var writes = new List<Task>();
        for (var key = 2; key < 10; key++)
        {
            writes.Add(pieces.InsertAsync(PieceSchema.Of(key, name: 8, data: 32 * 1024), cancellation.Token).AsTask());
        }

        // A caller can keep a later registration on the same token after cancellation.
        using var registration = keepRegistration ? cancellation.Token.Register(static () => { }) : default;
        var held = writes[^1].ContinueWith(_ => hold.Hold(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            await cancellation.CancelAsync();
            await hold.ReachedAsync();
            foreach (var writing in writes)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
            }

            Assert.Equal(3 * writes.Count, _watched.Count);
            ExpectReleased();
            Assert.False(hold.HasContinued);
        }
        finally
        {
            hold.Release();
            await held.WaitAsync(Bound);
            link.Release();
            await ApplicationWait.WithCaptureAsync(taken.WaitAsync(Bound), child);
        }
    }

    private static async Task ExpectRefusedAsync(EngineDatabase child, bool cancel, CancellationToken cancellationToken)
    {
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8), cancellationToken).AsTask();
        if (cancel)
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
            Assert.Equal(cancellationToken, cancelled.CancellationToken);
        }
        else
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => writing.WaitAsync(Bound));
        }
    }

    private async Task CancelGroupAsync(EngineDatabase child, CancellationTokenSource cancellation, bool inBatch)
    {
        var writes = new List<Task>();
        for (var index = 0; index < 8; index++)
        {
            var name = new string('u', 32 * 1024);
            _watched.Add(new WeakReference(name));
            var update = child.Set<PieceSchema.Piece>().CreateUpdate(1L);
            update.Assign("Name", name);
            if (inBatch)
            {
                var batch = child.CreateWriteBatch();
                batch.Update(update);
                writes.Add(batch.CommitAsync(cancellation.Token).AsTask());
            }
            else
            {
                writes.Add(update.CommitAsync(cancellation.Token).AsTask());
            }
        }

        Assert.All(writes, writing => Assert.False(writing.IsCompleted));
        await cancellation.CancelAsync();
        foreach (var writing in writes)
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
            Assert.Equal(cancellation.Token, cancelled.CancellationToken);
        }
    }

    private void Watch(ChildSender sender, ForwardedCall call)
    {
        _sender = sender;
        _watched.Add(new WeakReference(call));
        _watched.Add(new WeakReference(call.Request));
        _watched.Add(call.Request.WatchFirstPayload());
    }

    private void ExpectReleased()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var live = _watched.Count(reference => reference.IsAlive);
        Assert.Equal((0, 0), (_sender!.QueuedCount, live));
    }
}
