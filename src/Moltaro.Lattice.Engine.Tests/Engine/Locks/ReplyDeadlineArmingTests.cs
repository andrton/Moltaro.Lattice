using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

// The premise of LockPeer.NextArmedAsync: a child's request can be taken before its reply deadline
// is armed, and a timer armed after the controlled clock moved counts from the moved clock.
public sealed class ReplyDeadlineArmingTests
{
    [Fact]
    public async Task A_request_can_be_taken_before_its_reply_deadline_is_armed()
    {
        var inner = new ControlledTime();
        var time = new FirstTimerGate(inner);
        var lifecycle = new InstanceLifecycle(this);
        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);
        var options = new LatticeDatabaseOptions
        {
            Role = LatticeRoleEnum.Child,
            SlowPeerTimeout = TimeSpan.FromSeconds(4),
            SynchronizationTimeout = TimeSpan.FromSeconds(7),
        };
        var client = new ChildLockConnection(options, new PositionClock(1, lifecycle, time), time, () => { }, () => { },
            new MemoryBudget());

        var pending = Task.Run(() => client.AcquireAsync("team", LatticeLockModeEnum.Exclusive, default, false).AsTask());
        await time.Entered.Task.WaitAsync(Bound);
        Assert.True(client.TryDequeue(out var acquire));
        Assert.Equal(Acquire(1), acquire);
        Assert.Equal(0, inner.ArmCount);

        inner.Advance(options.SlowPeerTimeout);
        Assert.Equal(0, inner.DeliverDueTimers());
        time.Proceed.SetResult();
        await Eventually.HoldsAsync(() => inner.ArmCount == 1, "The child did not arm the reply deadline.");
        Assert.Equal(0, inner.DeliverDueTimers());
        Assert.False(client.TryDequeue(out _));
        Assert.False(pending.IsCompleted);

        inner.Advance(options.SlowPeerTimeout);
        Assert.Equal(1, inner.DeliverDueTimers());
        LockRequest cancel = default;
        await Eventually.HoldsAsync(() => client.TryDequeue(out cancel), "The child did not cancel the expired request.");
        Assert.Equal(Cancel(1), cancel);
        client.End();
        var error = await Assert.ThrowsAsync<LatticeException>(() => pending.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
    }

    // Holds the first timer the child creates until the test lets it proceed.
    private sealed class FirstTimerGate(ControlledTime inner) : TimeProvider
    {
        private int _gated;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Interlocked.Exchange(ref _gated, 1) == 0)
            {
                Entered.SetResult();
                Proceed.Task.Wait();
            }

            return inner.CreateTimer(callback, state, dueTime, period);
        }
    }
}
