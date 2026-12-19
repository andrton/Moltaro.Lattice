using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

// The guarantee of LockPeer.NextArmedAsync, whichever order the child sends a request and arms its
// reply deadline in: the child is held where it arms the deadline, and the request is not handed out.
public sealed class ReplyDeadlineArmingTests
{
    [Fact]
    public async Task A_request_is_taken_for_moving_the_clock_only_once_its_reply_deadline_is_armed()
    {
        FirstTimerGate? gate = null;
        var peer = new LockPeer(childTime: time => gate = new FirstTimerGate(time));
        var arms = peer.Time.ArmCount;
        var pending = Task.Run(() => peer.Request());

        // The child is held where it arms the deadline. A request it has sent by then is in the outbox, and a
        // helper that did not wait for the arm would return it at once.
        await gate!.Entered.Task.WaitAsync(Bound);
        var next = peer.NextArmedAsync(arms);
        Assert.False(next.IsCompleted);
        gate.Proceed.SetResult();
        Assert.Equal(Acquire(1), await next.WaitAsync(Bound));

        peer.Advance(peer.Options.SlowPeerTimeout);
        Assert.Equal(Cancel(1), await peer.NextAsync());
        peer.Client.End();
        await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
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
