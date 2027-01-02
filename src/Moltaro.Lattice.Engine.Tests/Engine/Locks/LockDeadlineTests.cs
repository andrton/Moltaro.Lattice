using Moltaro.Lattice.Engine.Tests.Engine.Positions;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

// A grant is decided at the master using elapsed time and cancellation state.
// Callback delivery can lag behind both. The holder itself has no expiry.
public sealed class LockDeadlineTests
{
    private const string Name = "dispatch";
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(4);

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Cancellation_only_wins_if_observed_before_the_contention_deadline(int ticks)
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var locks = master.Locks;
        var holder = await locks.AcquireExclusiveAsync(Name).AsTask().WaitAsync(Bound);
        using var cancel = new CancellationTokenSource();
        var required = locks.AcquireSharedAsync(Name, DefaultWait, cancel.Token).AsTask();
        var optional = locks.TryAcquireSharedAsync(Name, DefaultWait, cancel.Token).AsTask();
        Assert.False(required.IsCompleted);
        Assert.False(optional.IsCompleted);

        time.Advance(DefaultWait + TimeSpan.FromTicks(ticks));
        await cancel.CancelAsync();
        time.Advance(Tick);
        time.DeliverDueTimers();
        if (ticks < 0)
        {
            var first = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => required.WaitAsync(Bound));
            var second = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => optional.WaitAsync(Bound));
            Assert.Equal(cancel.Token, first.CancellationToken);
            Assert.Equal(cancel.Token, second.CancellationToken);
        }
        else
        {
            await ExpectTimeoutAsync(required);
            Assert.Null(await optional.WaitAsync(Bound));
        }

        await holder.DisposeAsync();
        await using var next = await locks.TryAcquireExclusiveAsync(Name);
        Assert.NotNull(next);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Each_call_has_its_own_contention_budget_and_the_holder_has_no_lease(bool shared)
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var locks = master.Locks;
        await using var holder = await locks.AcquireExclusiveAsync(Name).AsTask().WaitAsync(Bound);

        var immediate = shared ? locks.TryAcquireSharedAsync(Name) : locks.TryAcquireExclusiveAsync(Name);
        Assert.Null(await immediate.AsTask().WaitAsync(Bound));
        var zero = shared ? locks.AcquireSharedAsync(Name, TimeSpan.Zero) : locks.AcquireExclusiveAsync(Name, TimeSpan.Zero);
        await ExpectTimeoutAsync(zero.AsTask());

        var shortWait = DefaultWait / 2;
        var longWait = DefaultWait * 2;
        var shorter = shared ? locks.AcquireSharedAsync(Name, shortWait) : locks.AcquireExclusiveAsync(Name, shortWait);
        var normal = shared ? locks.AcquireSharedAsync(Name) : locks.AcquireExclusiveAsync(Name);
        var longer = shared ? locks.TryAcquireSharedAsync(Name, longWait) : locks.TryAcquireExclusiveAsync(Name, longWait);
        Assert.False(shorter.IsCompleted);
        Assert.False(normal.IsCompleted);
        Assert.False(longer.IsCompleted);

        time.AdjustUtc(TimeSpan.FromDays(1));
        time.Advance(shortWait - Tick);
        time.DeliverDueTimers();
        Assert.False(shorter.IsCompleted);
        time.Advance(Tick);
        time.DeliverDueTimers();
        await ExpectTimeoutAsync(shorter.AsTask());
        Assert.False(normal.IsCompleted);

        time.Advance(shortWait - Tick);
        time.DeliverDueTimers();
        Assert.False(normal.IsCompleted);
        time.Advance(Tick);
        time.DeliverDueTimers();
        await ExpectTimeoutAsync(normal.AsTask());
        Assert.False(longer.IsCompleted);

        time.Advance(DefaultWait - Tick);
        time.DeliverDueTimers();
        Assert.False(longer.IsCompleted);
        time.Advance(Tick);
        time.DeliverDueTimers();
        Assert.Null(await longer.AsTask().WaitAsync(Bound));
        Assert.False(holder.LockLostToken.IsCancellationRequested);
        Assert.Null(await locks.TryAcquireSharedAsync(Name));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Release_observes_the_deadline_even_when_the_timer_is_late(int ticks)
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var locks = master.Locks;
        var holder = await locks.AcquireExclusiveAsync(Name).AsTask().WaitAsync(Bound);
        var reader = locks.AcquireSharedAsync(Name).AsTask();
        Assert.False(reader.IsCompleted);
        var late = time.QueueNotification();

        time.Advance(DefaultWait + TimeSpan.FromTicks(ticks));
        await holder.DisposeAsync();
        if (ticks < 0)
        {
            await using var grant = await reader.WaitAsync(Bound);
            time.Advance(Tick);
            late();
            Assert.False(grant.LockLostToken.IsCancellationRequested);
            Assert.Null(await locks.TryAcquireExclusiveAsync(Name));
        }
        else
        {
            await ExpectTimeoutAsync(reader);
            late();
        }

        await using var next = await locks.TryAcquireExclusiveAsync(Name);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task An_expired_one_tick_try_cannot_take_a_released_name_ahead_of_a_live_request()
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var locks = master.Locks;
        var holder = await locks.AcquireSharedAsync(Name).AsTask().WaitAsync(Bound);
        var late = locks.TryAcquireExclusiveAsync(Name, Tick).AsTask();
        var live = locks.AcquireExclusiveAsync(Name).AsTask();
        Assert.False(late.IsCompleted);
        Assert.False(live.IsCompleted);

        time.Advance(Tick);
        await holder.DisposeAsync();
        Assert.Null(await late.WaitAsync(Bound));
        await using var grant = await live.WaitAsync(Bound);
        Assert.Equal(LatticeLockModeEnum.Exclusive, grant.Mode);
    }

    [Fact]
    public async Task A_cancelled_writer_cannot_take_a_released_name_while_its_callback_is_held()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var locks = master.Locks;
        var reader = await locks.AcquireSharedAsync(Name).AsTask().WaitAsync(Bound);
        using var cancel = new CancellationTokenSource();
        var writer = locks.TryAcquireExclusiveAsync(Name, DefaultWait, cancel.Token).AsTask();
        var next = locks.AcquireExclusiveAsync(Name).AsTask();
        Assert.False(writer.IsCompleted);
        Assert.False(next.IsCompleted);

        using var notification = new HeldCancellation(cancel.Token);
        var cancelling = cancel.CancelAsync();
        try
        {
            await notification.ReachedAsync();
            await reader.DisposeAsync().AsTask().WaitAsync(Bound);
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.WaitAsync(Bound));
            Assert.Equal(cancel.Token, error.CancellationToken);
            await using var acquired = await next.WaitAsync(Bound);
            Assert.False(cancelling.IsCompleted);
            Assert.Null(await locks.TryAcquireSharedAsync(Name));
        }
        finally
        {
            notification.Release();
            await cancelling.WaitAsync(Bound);
        }
    }

    private static async Task ExpectTimeoutAsync(Task<ILatticeLockHandle> waiting)
    {
        var error = await Assert.ThrowsAsync<LatticeException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.LockAcquisitionTimeout, error.Error);
    }

    private static async Task<EngineDatabase> OpenAsync(ControlledTime time)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            LockAcquisitionTimeout = DefaultWait,
        }, new EngineTestInputs { OperationTime = time, DisableBackgroundMaintenance = true });

        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }
}
