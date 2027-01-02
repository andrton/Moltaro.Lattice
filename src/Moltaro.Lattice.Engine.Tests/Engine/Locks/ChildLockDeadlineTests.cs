using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

public sealed class ChildLockDeadlineTests
{
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    public async Task Only_confirmed_contention_means_an_empty_try_or_a_lock_timeout(bool tryOnly, int ticks)
    {
        var peer = new LockPeer();
        var timeout = TimeSpan.FromTicks(ticks);
        var waiting = peer.Request(timeout: timeout, tryOnly: tryOnly);
        Assert.Equal(Acquire(1, timeout: timeout), await peer.NextAsync());
        peer.Client.Receive(new LockReply(LockReplyKindEnum.Busy, 1));
        if (tryOnly)
        {
            Assert.Null(await waiting.WaitAsync(Bound));
        }
        else
        {
            await ErrorAsync(waiting, LatticeErrorEnum.LockAcquisitionTimeout);
        }

        Assert.False(peer.Client.TryDequeue(out _));
        Assert.Equal(0, peer.Retirements);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task Traffic_cannot_extend_the_reply_deadline_and_a_late_timer_cannot_let_a_grant_past_it(
        int days, bool delayTimer)
    {
        var peer = new LockPeer(slow: TimeSpan.FromDays(1));
        var timeout = TimeSpan.FromDays(days);
        var arms = peer.Time.ArmCount;
        var waiting = peer.Request(timeout: timeout, tryOnly: true);
        Assert.Equal(Acquire(1, timeout: timeout), await peer.NextArmedAsync(arms));
        peer.Advance(timeout + peer.Options.SlowPeerTimeout - Tick);
        var other = peer.Request("other", tryOnly: true);
        Assert.Equal(Acquire(2, "other"), await peer.NextAsync());
        peer.Client.Receive(new LockReply(LockReplyKindEnum.Busy, 2));
        Assert.Null(await other.WaitAsync(Bound));
        Assert.False(waiting.IsCompleted);
        Assert.False(peer.Client.TryDequeue(out _));

        peer.Time.Advance(Tick);
        if (delayTimer)
        {
            peer.Grant(1);
        }
        else
        {
            peer.Time.DeliverDueTimers();
        }

        Assert.Equal(Cancel(1), await peer.NextAsync());
        peer.Client.Receive(Retired(1));
        await ErrorAsync(waiting, LatticeErrorEnum.Unavailable);
        Assert.Equal(0, peer.Retirements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Neither_an_unavailable_master_nor_a_late_busy_reply_establishes_contention(bool lateBusy)
    {
        var peer = new LockPeer();
        var limit = TimeSpan.FromSeconds(2);
        var pending = peer.Request(timeout: limit, tryOnly: true);
        Assert.Equal(Acquire(1, timeout: limit), await peer.NextAsync());
        if (lateBusy)
        {
            peer.Time.Advance(limit + peer.Options.SlowPeerTimeout + Tick);
            peer.Client.Receive(new LockReply(LockReplyKindEnum.Busy, 1));
        }
        else
        {
            peer.Client.Receive(new LockReply(LockReplyKindEnum.Unavailable, 1));
        }

        await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
    }

    [Fact]
    public async Task A_missing_release_confirmation_fails_another_pending_request_on_the_same_connection()
    {
        var peer = new LockPeer();
        var held = await peer.HoldAsync();
        var lost = held.LockLostToken;
        var arms = peer.Time.ArmCount;
        var waiting = peer.Request("other", timeout: Bound);
        Assert.Equal(Acquire(2, "other", timeout: Bound), await peer.NextArmedAsync(arms));
        arms = peer.Time.ArmCount;
        var release = held.DisposeAsync().AsTask();
        Assert.Equal(Release(1), await peer.NextArmedAsync(arms));
        peer.Advance(peer.Options.SlowPeerTimeout - Tick);
        Assert.False(waiting.IsCompleted);
        Assert.False(release.IsCompleted);

        peer.Advance(Tick);
        await release.WaitAsync(Bound);
        await ErrorAsync(waiting, LatticeErrorEnum.Unavailable);
        Assert.True(lost.IsCancellationRequested);
        await Eventually.HoldsAsync(() => peer.Retirements == 1, "The original connection was not retired.");
        peer.Grant(2);
        peer.Client.Receive(Retired(1));
        Assert.False(peer.Client.TryDequeue(out _));
        Assert.Equal(1, peer.Retirements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Immediate_try_waits_for_local_application_on_its_own_deadline(bool expire)
    {
        var peer = new LockPeer();
        var arms = peer.Time.ArmCount;
        var pending = peer.Request(tryOnly: true);
        Assert.Equal(Acquire(1), await peer.NextArmedAsync(arms));
        peer.Advance(peer.Options.SlowPeerTimeout - Tick);
        arms = peer.Time.ArmCount;
        peer.Grant(1, 105);
        await Eventually.HoldsAsync(() => peer.Time.ArmCount > arms, "The child never armed the position wait.");
        peer.Apply(104);
        peer.Advance(peer.Options.SynchronizationTimeout - Tick);
        Assert.False(pending.IsCompleted);

        if (expire)
        {
            peer.Advance(Tick);
            Assert.Equal(Cancel(1), await peer.NextAsync());
            peer.Apply(105);
            peer.Client.Receive(Retired(1));
            await ErrorAsync(pending, LatticeErrorEnum.SynchronizationTimeout);
        }
        else
        {
            peer.Apply(106);
            var held = await pending.WaitAsync(Bound);
            Assert.NotNull(held);
            var release = held.DisposeAsync().AsTask();
            Assert.Equal(Release(1), await peer.NextAsync());
            peer.Client.Receive(Retired(1));
            await release.WaitAsync(Bound);
        }

        Assert.Equal(0, peer.Retirements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Losing_cleanup_confirmation_invalidates_the_original_connection_once(bool cancelled)
    {
        var peer = new LockPeer();
        var held = await peer.HoldAsync("held");
        var lost = held.LockLostToken;
        using var cancel = new CancellationTokenSource();
        var arms = peer.Time.ArmCount;
        var pending = peer.Request(timeout: Bound, cancellationToken: cancel.Token);
        Assert.Equal(Acquire(2, timeout: Bound), await peer.NextArmedAsync(arms));
        arms = peer.Time.ArmCount;
        if (cancelled)
        {
            await cancel.CancelAsync();
        }
        else
        {
            peer.Advance(Bound + peer.Options.SlowPeerTimeout);
        }

        Assert.Equal(Cancel(2), await peer.NextArmedAsync(arms));
        peer.Grant(2);
        peer.Advance(peer.Options.SlowPeerTimeout - Tick);
        Assert.False(lost.IsCancellationRequested);
        Assert.Equal(0, peer.Retirements);
        peer.Advance(Tick);
        await Eventually.HoldsAsync(() => peer.Retirements == 1, "The original connection was not retired.");
        Assert.True(lost.IsCancellationRequested);
        if (cancelled)
        {
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));
            Assert.Equal(cancel.Token, failure.CancellationToken);
        }
        else
        {
            await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
        }

        peer.Client.Receive(Retired(2));
        peer.Client.End();
        await held.DisposeAsync();
        Assert.Equal(1, peer.Retirements);
        await ErrorAsync(peer.Request("new"), LatticeErrorEnum.Unavailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lost_or_late_release_reply_does_not_replace_the_exception_from_protected_work(bool late)
    {
        var peer = new LockPeer();
        var handle = await peer.HoldAsync();
        var lost = handle.LockLostToken;
        var other = await peer.HoldAsync("other");
        var otherLost = other.LockLostToken;
        var arms = peer.Time.ArmCount;
        var work = FailInsideAsync(handle);
        Assert.Equal(Release(1), await peer.NextArmedAsync(arms));
        var second = handle.DisposeAsync().AsTask();
        Assert.False(peer.Client.TryDequeue(out _));
        peer.Advance(peer.Options.SlowPeerTimeout - Tick);
        Assert.False(work.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.False(lost.IsCancellationRequested);

        peer.Time.Advance(Tick);
        if (late)
        {
            peer.Client.Receive(Retired(1));
        }
        else
        {
            peer.Time.DeliverDueTimers();
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => work.WaitAsync(Bound));
        Assert.Equal("work", failure.Message);
        await second.WaitAsync(Bound);
        Assert.True(lost.IsCancellationRequested);
        Assert.True(otherLost.IsCancellationRequested);
        await Eventually.HoldsAsync(() => peer.Retirements == 1, "Missing release did not retire the connection.");
        await other.DisposeAsync();
        peer.Client.Receive(Retired(1));
        Assert.Equal(1, peer.Retirements);

        static async Task FailInsideAsync(ILatticeLockHandle handle)
        {
            await using var edit = handle;
            throw new InvalidOperationException("work");
        }
    }
}
