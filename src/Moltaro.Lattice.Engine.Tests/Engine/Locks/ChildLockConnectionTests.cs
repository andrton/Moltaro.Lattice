using Moltaro.Lattice.Engine.Tests.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

public sealed class ChildLockConnectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_before_submission_sends_nothing_and_after_delivery_cannot_revoke_a_handle(bool shared)
    {
        var peer = new LockPeer();
        using var cancel = new CancellationTokenSource();
        var mode = shared ? LatticeLockModeEnum.Shared : LatticeLockModeEnum.Exclusive;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            peer.Request(mode: mode, cancellationToken: new CancellationToken(true)).WaitAsync(Bound));
        Assert.False(peer.Client.TryDequeue(out _));

        var pending = peer.Request(mode: mode, cancellationToken: cancel.Token);
        var request = await peer.NextAsync();
        Assert.Equal(Acquire(request.Id, mode: mode), request);
        peer.Grant(request.Id);
        var held = await pending.WaitAsync(Bound);
        Assert.NotNull(held);
        Assert.Equal(mode, held.Mode);
        var lost = held.LockLostToken;
        await cancel.CancelAsync();
        Assert.False(lost.IsCancellationRequested);
        Assert.False(peer.Client.TryDequeue(out _));

        var releases = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => await held.DisposeAsync())).ToArray();
        Assert.Equal(Release(request.Id), await peer.NextAsync());
        Assert.All(releases, release => Assert.False(release.IsCompleted));
        peer.Client.Receive(Retired(request.Id));
        await Task.WhenAll(releases).WaitAsync(Bound);
        await held.DisposeAsync();
        peer.Client.End();
        Assert.False(lost.IsCancellationRequested);
        Assert.False(peer.Client.TryDequeue(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancel_crossing_a_grant_retires_it_even_before_the_reply_is_seen(bool duringCatchup)
    {
        await using var master = await OpenAsync(new ControlledTime());
        var connection = Connect(master);
        var peer = new LockPeer(master.Position.History);
        using var cancel = new CancellationTokenSource();
        master.Parts!.Clock.Publish(105);
        var pending = peer.Request(cancellationToken: cancel.Token);
        var grant = await connection.AcceptAsync(await peer.NextAsync());
        Assert.Equal(LockReplyKindEnum.Granted, grant.Kind);
        if (duringCatchup)
        {
            var arms = peer.Time.ArmCount;
            peer.Client.Receive(grant);
            await Eventually.HoldsAsync(() => peer.Time.ArmCount > arms, "The child did not wait for the grant position.");
        }

        Assert.False(pending.IsCompleted);
        await cancel.CancelAsync();
        var cleanup = await peer.NextAsync();
        Assert.Equal(Cancel(1), cleanup);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));
        peer.Client.Receive(await connection.AcceptAsync(cleanup));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));
        Assert.Equal(cancel.Token, error.CancellationToken);

        var newer = peer.Request();
        peer.Apply(105);
        peer.Client.Receive(grant);
        Assert.False(newer.IsCompleted);
        var newGrant = await connection.AcceptAsync(await peer.NextAsync());
        peer.Client.Receive(newGrant);
        var held = await newer.WaitAsync(Bound);
        Assert.NotNull(held);
        peer.Client.Receive(await connection.AcceptAsync(cleanup));
        peer.Client.Receive(await connection.AcceptAsync(Release(1)));
        Assert.False(held.LockLostToken.IsCancellationRequested);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));
        var release = held.DisposeAsync().AsTask();
        Assert.Equal(Release(2), await peer.NextAsync());
        peer.Client.Receive(await connection.AcceptAsync(Release(2)));
        await release.WaitAsync(Bound);
        Assert.Equal(0, peer.Retirements);
        connection.End();
    }

    [Fact]
    public async Task Another_name_can_be_delivered_and_released_while_a_grant_waits_for_local_application()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var connection = Connect(master);
        var peer = new LockPeer(master.Position.History);
        var clock = master.Parts!.Clock;
        clock.Publish(104);
        peer.Apply(104);
        var first = peer.Request("other");
        var earlier = await connection.AcceptAsync(await peer.NextAsync());
        Assert.Equal(new LockReply(LockReplyKindEnum.Granted, 1, clock.At(104)), earlier);

        clock.Publish(105);
        var waiting = peer.Request();
        var later = await connection.AcceptAsync(await peer.NextAsync());
        Assert.Equal(new LockReply(LockReplyKindEnum.Granted, 2, clock.At(105)), later);
        var arms = peer.Time.ArmCount;
        peer.Client.Receive(later);
        await Eventually.HoldsAsync(() => peer.Time.ArmCount > arms, "The child never began catching up.");

        peer.Client.Receive(earlier);
        var independent = await first.WaitAsync(Bound);
        Assert.NotNull(independent);
        var release = independent.DisposeAsync().AsTask();
        peer.Client.Receive(await connection.AcceptAsync(await peer.NextAsync()));
        await release.WaitAsync(Bound);
        await using var other = await master.Locks.AcquireExclusiveAsync("other", TimeSpan.Zero);
        Assert.False(waiting.IsCompleted);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));

        peer.Apply(105);
        var ready = await waiting.WaitAsync(Bound);
        Assert.NotNull(ready);
        var final = ready.DisposeAsync().AsTask();
        peer.Client.Receive(await connection.AcceptAsync(await peer.NextAsync()));
        await final.WaitAsync(Bound);
        connection.End();
    }

    [Fact]
    public async Task Another_name_can_be_acquired_and_released_before_a_cancel_is_confirmed()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var connection = Connect(master);
        var peer = new LockPeer(master.Position.History);
        using var cancel = new CancellationTokenSource();
        var waiting = peer.Request(cancellationToken: cancel.Token);
        var first = await connection.AcceptAsync(await peer.NextAsync());
        Assert.Equal(LockReplyKindEnum.Granted, first.Kind);
        await cancel.CancelAsync();
        var cleanup = await peer.NextAsync();
        Assert.Equal(Cancel(1), cleanup);
        var confirmation = await connection.AcceptAsync(cleanup);

        var another = peer.Request("other");
        var request = await peer.NextAsync();
        Assert.Equal(Acquire(2, "other"), request);
        peer.Client.Receive(await connection.AcceptAsync(request));
        var held = await another.WaitAsync(Bound);
        Assert.NotNull(held);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("other"));
        var release = held.DisposeAsync().AsTask();
        peer.Client.Receive(await connection.AcceptAsync(await peer.NextAsync()));
        await release.WaitAsync(Bound);
        await using var local = await master.Locks.AcquireExclusiveAsync("other", TimeSpan.Zero);

        peer.Client.Receive(confirmation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        peer.Client.Receive(first);
        Assert.Equal(0, peer.Retirements);
        Assert.False(peer.Client.TryDequeue(out _));
        connection.End();
    }

    [Fact]
    public async Task An_applied_sequence_from_another_history_cannot_deliver_the_grant()
    {
        var peer = new LockPeer(history: 12);
        peer.Apply(105);
        var other = await peer.HoldAsync("other");
        var lost = other.LockLostToken;
        var waiting = peer.Request(tryOnly: true);
        Assert.Equal(Acquire(2), await peer.NextAsync());
        peer.Client.Receive(new LockReply(LockReplyKindEnum.Granted, 2, new LatticePosition(13, 0, 105)));
        Assert.Equal(Cancel(2), await peer.NextAsync());
        peer.Client.Receive(Retired(2));
        await ErrorAsync(waiting, LatticeErrorEnum.HistoryMismatch);
        Assert.False(lost.IsCancellationRequested);
        Assert.Equal(0, peer.Retirements);
        var release = other.DisposeAsync().AsTask();
        Assert.Equal(Release(1), await peer.NextAsync());
        peer.Client.Receive(Retired(1));
        await release.WaitAsync(Bound);
    }

    [Fact]
    public async Task Cancellation_observed_before_the_callback_runs_prevents_delivery()
    {
        var peer = new LockPeer();
        using var cancel = new CancellationTokenSource();
        var pending = peer.Request(cancellationToken: cancel.Token);
        Assert.Equal(Acquire(1), await peer.NextAsync());
        using var callback = new HeldCancellation(cancel.Token);
        var cancelling = cancel.CancelAsync();
        await callback.ReachedAsync();
        try
        {
            await Task.Run(() => peer.Grant(1)).WaitAsync(Bound);
            Assert.Equal(Cancel(1), await peer.NextAsync());
            peer.Client.Receive(Retired(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));
        }
        finally
        {
            callback.Release();
            await cancelling.WaitAsync(Bound);
        }

        Assert.False(peer.Client.TryDequeue(out _));
    }

    [Fact]
    public async Task Loss_ends_all_waits_even_when_the_child_has_applied_the_position_but_not_notified_the_waiter()
    {
        var peer = new LockPeer();
        var held = await peer.HoldAsync();
        var lost = held.LockLostToken;
        var releasing = await peer.HoldAsync("second");
        var releasingLost = releasing.LockLostToken;
        var release = releasing.DisposeAsync().AsTask();
        Assert.Equal(Release(2), await peer.NextAsync());
        var pending = peer.Request("third");
        Assert.Equal(Acquire(3, "third"), await peer.NextAsync());
        var applying = peer.Request("fourth");
        Assert.Equal(Acquire(4, "fourth"), await peer.NextAsync());
        var arms = peer.Time.ArmCount;
        peer.Grant(4, 105);
        await Eventually.HoldsAsync(() => peer.Time.ArmCount > arms, "The application wait never began.");
        peer.Clock.Publish(105);

        using var callback = new HeldEngineCallback();
        using var registration = lost.Register(callback.Hold);
        var ending = Task.Run(peer.Client.End);
        try
        {
            await callback.ReachedAsync();
            await ending.WaitAsync(Bound);
            peer.Clock.Wake();
            await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
            await ErrorAsync(applying, LatticeErrorEnum.Unavailable);
            await release.WaitAsync(Bound);
            await held.DisposeAsync();
            Assert.True(releasingLost.IsCancellationRequested);
            Assert.False(callback.HasContinued);
        }
        finally
        {
            callback.Release();
        }

        Assert.Equal(0, peer.Retirements);
        await Eventually.HoldsAsync(() => peer.Time.LiveTimers == 0, "A waiter survived connection loss.");
    }

    [Fact]
    public async Task Lost_release_confirmation_on_the_old_link_cannot_retire_a_replacement_using_the_same_id()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var first = Connect(master);
        var old = new LockPeer(master.Position.History);
        var waiting = old.Request();
        old.Client.Receive(await first.AcceptAsync(await old.NextAsync()));
        var handle = await waiting.WaitAsync(Bound);
        Assert.NotNull(handle);
        var lost = handle.LockLostToken;
        var arms = old.Time.ArmCount;
        var release = handle.DisposeAsync().AsTask();
        var message = await old.NextArmedAsync(arms);
        var reply = await first.AcceptAsync(message);

        var second = Connect(master);
        var next = new LockPeer(master.Position.History);
        var again = next.Request();
        var request = await next.NextAsync();
        Assert.Equal(message.Id, request.Id);
        next.Client.Receive(await second.AcceptAsync(request));
        var fresh = await again.WaitAsync(Bound);
        Assert.NotNull(fresh);

        old.Advance(old.Options.SlowPeerTimeout);
        await release.WaitAsync(Bound);
        Assert.True(lost.IsCancellationRequested);
        first.End();
        old.Client.Receive(reply);
        old.Client.Receive(await first.AcceptAsync(message));
        old.Grant(1);
        Assert.False(fresh.LockLostToken.IsCancellationRequested);
        Assert.Equal(0, next.Retirements);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));
        var final = fresh.DisposeAsync().AsTask();
        next.Client.Receive(await second.AcceptAsync(await next.NextAsync()));
        await final.WaitAsync(Bound);
        second.End();
    }

    [Fact]
    public async Task Concurrent_requests_leave_in_acquisition_order_before_their_cancellations()
    {
        using var cancel = new CancellationTokenSource();
        var peer = new LockPeer();
        var pending = new Task<ILatticeLockHandle?>[32];
        Parallel.For(0, pending.Length, index =>
            pending[index] = peer.Request($"name:{index}", cancellationToken: cancel.Token));
        await cancel.CancelAsync();
        var names = new HashSet<string>();
        var ids = new HashSet<ulong>();
        ulong previous = 0;
        for (var index = 0; index < pending.Length; index++)
        {
            var sent = await peer.NextAsync();
            Assert.Equal(LockRequestKindEnum.Acquire, sent.Kind);
            Assert.True(sent.Id > previous);
            Assert.True(names.Add(sent.Name!));
            ids.Add(sent.Id);
            previous = sent.Id;
        }

        for (var index = 0; index < pending.Length; index++)
        {
            var sent = await peer.NextAsync();
            Assert.Equal(LockRequestKindEnum.Cancel, sent.Kind);
            Assert.True(ids.Remove(sent.Id));
            peer.Client.Receive(Retired(sent.Id));
        }

        foreach (var request in pending)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Bound));
        }

        Assert.False(peer.Client.TryDequeue(out _));
        await Eventually.HoldsAsync(() => peer.Time.LiveTimers == 0, "A cancelled request kept its timer.");
    }

    [Fact]
    public async Task A_failing_retirement_callback_cannot_replace_the_cancellation_that_required_cleanup()
    {
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new LockPeer(retire: () =>
        {
            notified.TrySetResult();
            throw new IOException("The transport is already closed.");
        });
        using var cancel = new CancellationTokenSource();
        var arms = peer.Time.ArmCount;
        var pending = peer.Request(cancellationToken: cancel.Token);
        Assert.Equal(Acquire(1), await peer.NextArmedAsync(arms));
        arms = peer.Time.ArmCount;
        await cancel.CancelAsync();
        Assert.Equal(Cancel(1), await peer.NextArmedAsync(arms));
        peer.Advance(peer.Options.SlowPeerTimeout);
        await notified.Task.WaitAsync(Bound);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));
        Assert.Equal(cancel.Token, cancelled.CancellationToken);
        peer.Client.End();
        Assert.Equal(1, peer.Retirements);
    }

    [Fact]
    public async Task Returning_from_a_concurrent_end_means_every_old_handle_has_lost_ownership()
    {
        var peer = new LockPeer();
        var held = new List<ILatticeLockHandle>();
        for (var index = 0; index < 64; index++)
        {
            held.Add(await peer.HoldAsync($"owner:{index}"));
        }

        var tokens = held.Select(handle => handle.LockLostToken).ToArray();
        var reentered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = tokens[0].Register(() =>
        {
            peer.Client.End();
            reentered.TrySetResult(tokens.All(token => token.IsCancellationRequested));
        });

        await Task.Run(peer.Client.End).WaitAsync(Bound);
        Assert.True(await reentered.Task.WaitAsync(Bound));
        foreach (var handle in held)
        {
            await handle.DisposeAsync().AsTask().WaitAsync(Bound);
        }

        Assert.False(peer.Client.TryDequeue(out _));
        Assert.Equal(0, peer.Retirements);
    }

    [Fact]
    public async Task A_notification_failure_cannot_leave_an_invisible_request()
    {
        var peer = new LockPeer(notify: () => throw new IOException("Sender failed."));
        await ErrorAsync(peer.Request(tryOnly: true), LatticeErrorEnum.Unavailable);
        await Eventually.HoldsAsync(() => peer.Retirements == 1, "The failed sender remained usable.");
        Assert.False(peer.Client.TryDequeue(out _));
        await ErrorAsync(peer.Request(), LatticeErrorEnum.Unavailable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_blocked_transport_callback_cannot_block_the_receiver(bool sending)
    {
        using var callback = new HeldEngineCallback();
        var peer = new LockPeer(notify: sending ? callback.Hold : null, retire: sending ? null : callback.Hold);
        var arms = peer.Time.ArmCount;
        var pending = Task.Run(() => peer.Request());
        if (!sending)
        {
            Assert.Equal(Acquire(1), await peer.NextArmedAsync(arms));
            arms = peer.Time.ArmCount;
            peer.Advance(peer.Options.SlowPeerTimeout);
            Assert.Equal(Cancel(1), await peer.NextArmedAsync(arms));
        }

        var retirement = sending ? Task.CompletedTask : Task.Run(() => peer.Advance(peer.Options.SlowPeerTimeout));
        try
        {
            await callback.ReachedAsync();
            await Task.Run(peer.Client.End).WaitAsync(Bound);
            Assert.False(callback.HasContinued);
        }
        finally
        {
            callback.Release();
        }

        await retirement.WaitAsync(Bound);
        await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
    }
}
