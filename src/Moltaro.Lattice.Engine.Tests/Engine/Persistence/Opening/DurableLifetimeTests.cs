using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Opening;

public sealed class DurableLifetimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Caller_cancellation_prevents_ready_even_while_another_notification_is_blocked(bool duringAcquisition)
    {
        using var caller = new CancellationTokenSource();
        using var acquired = new HeldEngineCallback();
        using var beforeReady = new HeldEngineCallback();
        using var notification = new HeldEngineCallback();
        var provider = new ControlledProvider { Acquiring = _ => acquired.HoldAsync() };
        await using var master = EngineDatabase.Create(provider.Options(PieceSchema.Schema),
            new EngineTestInputs { BeforeMasterReady = duringAcquisition ? null : beforeReady.Hold });
        var opening = master.OpenAsync(caller.Token).AsTask();
        await acquired.ReachedAsync(opening);
        if (!duringAcquisition)
        {
            acquired.Release();
            await beforeReady.ReachedAsync(opening);
        }

        // A later registration runs first. While it waits, linked tokens have
        // received no notification even though the caller has already cancelled.
        using var registration = caller.Token.Register(notification.Hold);
        var cancelling = caller.CancelAsync();
        try
        {
            await notification.ReachedAsync(cancelling);
            Assert.True(caller.IsCancellationRequested);
            acquired.Release();
            beforeReady.Release();
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(Bound));
            Assert.Equal(caller.Token, failure.CancellationToken);
            Assert.True(provider.CancelledAtClose);
            Assert.True(provider.Released);
            Assert.Equal(1, provider.CloseCalls);
            Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
            Assert.False(notification.HasContinued);
        }
        finally
        {
            notification.Release();
            await cancelling.WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task A_failed_acquisition_returns_its_original_error_and_transfers_no_session()
    {
        var occupied = new LatticeException(LatticeErrorEnum.Unavailable, "The store already has a master.");
        var provider = new ControlledProvider { Acquiring = _ => Task.FromException(occupied) };
        await using var master = LatticeDatabase.Create(provider.Options());
        var opening = master.OpenAsync().AsTask();
        var failure = await Assert.ThrowsAsync<LatticeException>(() => opening);
        Assert.Equal(occupied.Error, failure.Error);
        Assert.Contains(occupied.Message, failure.Message);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        Assert.Equal(0, provider.CloseCalls);
    }

    // The store's head names an entry its journal does not hold, so the replay fails after the session is given.
    [Fact]
    public async Task A_replay_that_fails_after_the_session_is_given_leaves_only_the_unspent_open_budget_for_release()
    {
        var written = new ControlledProvider();
        await using (var writer = await written.OpenJournalOnlyAsync(PieceSchema.Schema))
        {
            await writer.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 1));
        }

        var time = new ControlledTime();
        var releasing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider
        {
            Saved = written.Catalog.ToArray(),
            Head = written.Head,
            Acquiring = _ =>
            {
                time.Advance(TimeSpan.FromSeconds(7));
                return Task.CompletedTask;
            },
            Releasing = token =>
            {
                releasing.SetResult(token);
                return finish.Task.WaitAsync(Bound, token);
            },
        };
        await using var master = EngineDatabase.Create(provider.Options(timeout: TimeSpan.FromSeconds(10)),
            new EngineTestInputs { DeliveryTime = time });
        var opening = master.OpenAsync().AsTask();
        try
        {
            var token = await releasing.Task.WaitAsync(Bound);
            time.Advance(TimeSpan.FromMilliseconds(2999));
            time.DeliverDueTimers();
            Assert.False(token.IsCancellationRequested);
            Assert.False(opening.IsCompleted);

            time.Advance(TimeSpan.FromMilliseconds(1));
            time.DeliverDueTimers();
            Assert.True(token.IsCancellationRequested);
        }
        finally
        {
            finish.TrySetResult();
        }

        var failure = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
    }

    // The check of the stored catalog (ILatticePersistenceProvider.OpenAsync) refuses it inside the provider's
    // open: the provider lets the store go, and no session is given, so none is closed.
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task A_failed_validation_ends_the_open_before_a_session_is_given_and_no_session_is_closed()
    {
        var releasing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider
        {
            Saved = [],
            Releasing = token =>
            {
                releasing.SetResult(token);
                return Task.CompletedTask;
            },
        };
        await using var master = LatticeDatabase.Create(provider.Options(timeout: TimeSpan.FromSeconds(10)));
        var failure = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.False(releasing.Task.IsCompleted);
        Assert.True(provider.Released);
        Assert.Equal(0, provider.CloseCalls);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task A_validation_failure_ends_the_open_before_a_session_is_given_so_no_stalled_release_holds_it()
    {
        var provider = new ControlledProvider
        {
            Saved = await DurableCatalogTests.CatalogAsync(PieceSchema.Schema),
            Releasing = token => Task.Delay(Timeout.Infinite, token),
        };
        var other = LatticeSchema.Compile("""
            { "EntityTypes": [ { "Id": 1, "Name": "Note", "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" } ], "PrimaryKey": [1] } ] }
            """);
        await using var master = LatticeDatabase.Create(provider.Options(other, TimeSpan.FromSeconds(1)));
        var failure = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.InvalidSchema, failure.Error);
        Assert.False(provider.CancelledAtClose);
        Assert.True(provider.Released);
        Assert.Equal(0, provider.CloseCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_after_acquisition_discards_the_session_before_open_or_close_returns(bool close)
    {
        using var cancel = new CancellationTokenSource();
        var acquiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider
        {
            Acquiring = async token =>
            {
                acquiring.SetResult();
                await AwaitCancellationAsync(token);
            },
            Releasing = token => Task.FromCanceled(token),
        };
        await using var master = LatticeDatabase.Create(provider.Options(PieceSchema.Schema));
        var opening = master.OpenAsync(cancel.Token).AsTask();
        await acquiring.Task.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Loading, master.State);
        if (close)
        {
            await master.CloseAsync().AsTask().WaitAsync(Bound);
            Assert.True(provider.Released);
        }
        else
        {
            cancel.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(Bound));
        Assert.True(provider.CancelledAtClose);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
    }

    [Fact]
    public async Task A_session_delivered_at_expiry_gets_no_new_time_for_cleanup()
    {
        var provider = new ControlledProvider { Acquiring = AwaitCancellationAsync };
        await using var master = LatticeDatabase.Create(provider.Options(PieceSchema.Schema, TimeSpan.FromSeconds(1)));
        var failure = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.True(provider.CancelledAtClose);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
    }

    [Fact]
    public async Task Cancellation_just_before_ready_releases_native_memory_and_preserves_cancellation_if_cleanup_fails()
    {
        using var cancel = new CancellationTokenSource();
        var allocator = new CountingNativeAllocator();
        var provider = new ControlledProvider { Releasing = _ => Task.FromException(new IOException()) };
        await using var master = EngineDatabase.Create(provider.Options(PieceSchema.Schema), new EngineTestInputs
        {
            Allocator = allocator,
            BeforeMasterReady = cancel.Cancel,
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.OpenAsync(cancel.Token).AsTask().WaitAsync(Bound));
        Assert.True(provider.CancelledAtClose);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        allocator.ExpectEverythingReturned();
    }

    [Fact]
    public async Task Graceful_shutdown_gets_a_finite_deadline_even_without_a_waiter_token()
    {
        var provider = new ControlledProvider { Releasing = AwaitCancellationAsync };
        await using var master = await LatticeDatabase.OpenAsync(provider.Options(PieceSchema.Schema, TimeSpan.FromSeconds(1)));
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.False(provider.CancelledAtClose);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
    }

    [Fact]
    public async Task Cancelling_one_close_waiter_leaves_the_shared_release_running_with_its_own_budget()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider
        {
            Releasing = token =>
            {
                started.SetResult(token);
                return finish.Task.WaitAsync(Bound, token);
            },
        };
        await using var master = await LatticeDatabase.OpenAsync(provider.Options(PieceSchema.Schema));
        using var cancel = new CancellationTokenSource();
        var first = master.CloseAsync(cancel.Token).AsTask();
        var second = master.CloseAsync().AsTask();
        try
        {
            var token = await started.Task.WaitAsync(Bound);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Bound));
            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }

        await second.WaitAsync(Bound);
        Assert.True(provider.Released);
        await master.DisposeAsync();
        Assert.Equal(1, provider.CloseCalls);
    }

    private static async Task AwaitCancellationAsync(CancellationToken token)
    {
        var elapsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => elapsed.TrySetResult());
        await elapsed.Task.WaitAsync(Bound);
    }
}
