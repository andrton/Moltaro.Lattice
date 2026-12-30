using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

// Calls on a local master register a waiter before returning a pending task.
// Holding the first grants gives every later arrival a known place in the queue.
public sealed class LockQueueTests
{
    private const string Team = "team";

    [Fact]
    public async Task A_writer_precedes_later_readers_and_the_whole_group_precedes_the_next_writer()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var locks = master.Locks;
        var first = await locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
        var second = await locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
        var editor = locks.AcquireExclusiveAsync(Team).AsTask();
        var left = locks.AcquireSharedAsync(Team).AsTask();
        var right = locks.TryAcquireSharedAsync(Team, Bound).AsTask();
        var tail = locks.AcquireExclusiveAsync(Team).AsTask();
        Assert.Null(await locks.TryAcquireSharedAsync(Team));
        Assert.False(left.IsCompleted);
        Assert.False(right.IsCompleted);
        Assert.False(tail.IsCompleted);

        await first.DisposeAsync();
        Assert.False(editor.IsCompleted);
        await second.DisposeAsync();
        var editing = await editor.WaitAsync(Bound);
        Assert.False(left.IsCompleted);
        Assert.False(right.IsCompleted);
        Assert.False(tail.IsCompleted);

        await editing.DisposeAsync();
        var reading = await left.WaitAsync(Bound);
        var alsoReading = await right.WaitAsync(Bound);
        Assert.NotNull(alsoReading);
        Assert.False(tail.IsCompleted);
        await reading.DisposeAsync();
        Assert.False(tail.IsCompleted);
        await alsoReading.DisposeAsync();

        await using var last = await tail.WaitAsync(Bound);
        Assert.Null(await locks.TryAcquireSharedAsync(Team));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_the_middle_and_front_writers_admits_all_readers_beside_an_existing_reader(bool cancelMiddle)
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var locks = master.Locks;
        var interval = TimeSpan.FromSeconds(1);
        using var front = new CancellationTokenSource();
        using var middle = new CancellationTokenSource();

        await using var first = await locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
        var editor = locks.TryAcquireExclusiveAsync(Team, interval * 2, front.Token).AsTask();
        var left = locks.AcquireSharedAsync(Team).AsTask();
        var next = locks.TryAcquireExclusiveAsync(Team, interval, middle.Token).AsTask();
        var right = locks.AcquireSharedAsync(Team).AsTask();
        Assert.False(editor.IsCompleted);
        Assert.False(next.IsCompleted);

        if (cancelMiddle)
        {
            await middle.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(Bound));
        }
        else
        {
            time.Advance(interval);
            time.DeliverDueTimers();
            Assert.Null(await next.WaitAsync(Bound));
        }

        Assert.False(left.IsCompleted);
        Assert.False(right.IsCompleted);
        Assert.Null(await locks.TryAcquireSharedAsync(Team));
        if (cancelMiddle)
        {
            time.Advance(interval * 2);
            time.DeliverDueTimers();
            Assert.Null(await editor.WaitAsync(Bound));
        }
        else
        {
            await front.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editor.WaitAsync(Bound));
        }

        await using var one = await left.WaitAsync(Bound);
        await using var two = await right.WaitAsync(Bound);
        Assert.False(first.LockLostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Early_return_and_concurrent_disposal_release_only_their_own_acquisition()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var locks = master.Locks;
        async Task ReadAsync()
        {
            await using var read = await locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
            await Task.Yield();
            if (await locks.TryAcquireExclusiveAsync(Team) is null)
            {
                return;
            }

            Assert.Fail("An exclusive request passed a shared holder.");
        }

        await ReadAsync();
        var first = await locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
        var lost = first.LockLostToken;
        var second = await locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
        var writer = locks.AcquireExclusiveAsync(Team).AsTask();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task ReleaseAsync()
        {
            await start.Task;
            await first.DisposeAsync();
        }

        var releases = Task.WhenAll(ReleaseAsync(), ReleaseAsync());
        start.SetResult();
        await releases.WaitAsync(Bound);
        Assert.False(lost.IsCancellationRequested);
        Assert.False(writer.IsCompleted);

        await second.DisposeAsync();
        await using var granted = await writer.WaitAsync(Bound);
        await first.DisposeAsync();
        Assert.Null(await locks.TryAcquireSharedAsync(Team));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_signals_each_holder_refuses_waiters_and_allows_callbacks_to_reenter(bool fault)
    {
        await using var master = await OpenAsync(new ControlledTime());
        var locks = master.Locks;
        var holder = await locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var other = await locks.AcquireSharedAsync("other").AsTask().WaitAsync(Bound);
        var firstLost = holder.LockLostToken;
        var otherLost = other.LockLostToken;
        var waiting = locks.TryAcquireSharedAsync(Team, Bound).AsTask();
        var another = locks.AcquireExclusiveAsync("other").AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.False(another.IsCompleted);

        var reentered = new TaskCompletionSource<Task<ILatticeLockHandle?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = firstLost.Register(() => reentered.SetResult(locks.TryAcquireExclusiveAsync("different").AsTask()));
        if (fault)
        {
            await MasterFault.FaultAsync(master, id: 1);
        }
        else
        {
            await master.CloseAsync().AsTask().WaitAsync(Bound);
        }

        var call = await reentered.Task.WaitAsync(Bound);
        if (fault)
        {
            await ExpectUnavailableAsync(call);
        }
        else
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => call.WaitAsync(Bound));
        }

        await ExpectUnavailableAsync(waiting);
        await ExpectUnavailableAsync(another);
        Assert.True(firstLost.IsCancellationRequested);
        Assert.True(otherLost.IsCancellationRequested);
        await holder.DisposeAsync();
        await other.DisposeAsync();
    }

    [Fact]
    public async Task Requests_on_other_names_progress_while_a_writer_waits_and_churn_leaves_no_timers()
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var locks = master.Locks;
        var baseline = time.LiveTimers;
        var held = await locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var blocked = locks.AcquireSharedAsync(Team).AsTask();

        for (var index = 0; index < 64; index++)
        {
            var name = $"turn:{index}";
            var editing = await locks.AcquireExclusiveAsync(name).AsTask().WaitAsync(Bound);
            var attempt = locks.TryAcquireSharedAsync(name, TimeSpan.FromMilliseconds(1)).AsTask();
            time.Advance(TimeSpan.FromMilliseconds(1));
            time.DeliverDueTimers();
            Assert.Null(await attempt.WaitAsync(Bound));
            await editing.DisposeAsync();
            await using var fresh = await locks.TryAcquireExclusiveAsync(name);
            Assert.NotNull(fresh);
        }

        Assert.False(blocked.IsCompleted);
        await held.DisposeAsync();
        var reader = await blocked.WaitAsync(Bound);
        await reader.DisposeAsync();
        Assert.Equal(baseline, time.LiveTimers);
    }

    [Fact]
    public async Task A_blocked_loss_callback_cannot_block_a_fresh_call_on_the_closing_master()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var locks = master.Locks;
        var holder = await locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        using var callback = new HeldEngineCallback();
        using var registration = holder.LockLostToken.Register(callback.Hold);
        var closing = Task.Run(async () => await master.CloseAsync());
        try
        {
            await callback.ReachedAsync();
            var separate = Task.Run(async () => await locks.TryAcquireSharedAsync("different"));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => separate.WaitAsync(Bound));
            Assert.False(callback.HasContinued);
        }
        finally
        {
            callback.Release();
            await closing.WaitAsync(Bound);
        }

        await holder.DisposeAsync();
    }

    private static async Task ExpectUnavailableAsync(Task pending)
    {
        var error = await Assert.ThrowsAsync<LatticeException>(() => pending.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
    }
}
