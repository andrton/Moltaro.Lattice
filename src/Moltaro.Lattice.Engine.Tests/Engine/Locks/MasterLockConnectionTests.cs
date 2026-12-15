using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.Engine.Tests.Replication.Locks.LockCodecTests;
using static Moltaro.Lattice.TestSupport.Concurrency.AdvisoryLocks;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

public sealed class MasterLockConnectionTests
{
    private const LatticeLockModeEnum Shared = LatticeLockModeEnum.Shared;

    [Theory(Skip = Planned)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_roles_use_the_same_encoded_limit_before_sending_or_granting(bool supplementary)
    {
        await using var master = await OpenAsync(new ControlledTime());
        var connection = Connect(master);
        var child = new LockPeer(master.Position.History);
        foreach (var size in new[] { NameBytes - 1, NameBytes })
        {
            var name = Name(size, supplementary);
            var pending = child.Request(name);
            var sent = await child.NextAsync();
            Assert.Equal(name, sent.Name);
            child.Client.Receive(await connection.AcceptAsync(sent));
            var held = await pending.WaitAsync(Bound);
            Assert.NotNull(held);
            Assert.Equal(name, held.Name);
            Assert.Null(await master.Locks.TryAcquireSharedAsync(name));

            var release = held.DisposeAsync().AsTask();
            child.Client.Receive(await connection.AcceptAsync(await child.NextAsync()));
            await release.WaitAsync(Bound);
            await using var local = await master.Locks.TryAcquireExclusiveAsync(name);
            Assert.NotNull(local);
        }

        var tooLong = Name(NameBytes + 1, supplementary);
        Assert.Throws<ArgumentException>(() => { _ = master.Locks.AcquireSharedAsync(tooLong); });
        Assert.Throws<ArgumentException>(() => { _ = child.Request(tooLong); });
        Assert.False(child.Client.TryDequeue(out _));
        connection.End();
    }

    [Fact(Skip = Planned)]
    public async Task Two_connections_and_the_master_share_one_queue_and_a_blocked_request_leaves_the_receiver_free()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var left = Connect(master);
        var right = Connect(master);
        var first = await left.AcceptAsync(Acquire(1, mode: Shared));
        Assert.Equal(new LockReply(LockReplyKindEnum.Granted, 1, master.Position), first);
        Assert.Equal(first, await right.AcceptAsync(Acquire(1, mode: Shared)));

        var queued = left.AcceptAsync(Acquire(2, timeout: Bound)).AsTask();
        Assert.False(queued.IsCompleted);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));
        Assert.Equal(new LockReply(LockReplyKindEnum.Busy, 2), await right.AcceptAsync(Acquire(2, mode: Shared)));
        var reader = right.AcceptAsync(Acquire(3, mode: Shared, timeout: Bound)).AsTask();
        Assert.Equal(LockReplyKindEnum.Granted, (await left.AcceptAsync(Acquire(3, "other"))).Kind);
        Assert.Equal(Retired(3), await left.AcceptAsync(Release(3)));
        Assert.Equal(Retired(1), await left.AcceptAsync(Release(1)));
        Assert.False(queued.IsCompleted);
        Assert.False(reader.IsCompleted);

        Assert.Equal(Retired(1), await right.AcceptAsync(Release(1)));
        Assert.Equal(new LockReply(LockReplyKindEnum.Granted, 2, master.Position), await queued.WaitAsync(Bound));
        Assert.False(reader.IsCompleted);
        Assert.Equal(Retired(2), await left.AcceptAsync(Release(2)));
        Assert.Equal(new LockReply(LockReplyKindEnum.Granted, 3, master.Position), await reader.WaitAsync(Bound));

        left.End();
        right.End();
        await using var end = await master.Locks.AcquireExclusiveAsync("team").AsTask().WaitAsync(Bound);
    }

    [Theory(Skip = Planned)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_or_end_removes_a_queued_writer_and_does_not_consume_the_next_grant(bool end)
    {
        await using var master = await OpenAsync(new ControlledTime());
        var old = Connect(master);
        await using var local = await master.Locks.AcquireSharedAsync("team");
        var waiting = old.AcceptAsync(Acquire(1, timeout: Bound)).AsTask();
        var later = master.Locks.AcquireSharedAsync("team").AsTask();
        Assert.False(later.IsCompleted);

        if (end)
        {
            old.End();
            old.End();
            Assert.Equal(LockReplyKindEnum.Unavailable, (await waiting.WaitAsync(Bound)).Kind);
            Assert.Equal(LockReplyKindEnum.Unavailable, (await old.AcceptAsync(Acquire(2, "fresh"))).Kind);
        }
        else
        {
            Assert.Equal(Retired(1), await old.AcceptAsync(Cancel(1)));
            Assert.Equal(Retired(1), await waiting.WaitAsync(Bound));
        }

        await using var next = await later.WaitAsync(Bound);
        old.End();
    }

    [Fact(Skip = Planned)]
    public async Task Reused_or_wrapped_acquisition_ids_cannot_acquire_a_second_name()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var connection = Connect(master);
        Assert.Equal(LockReplyKindEnum.Granted, (await connection.AcceptAsync(Acquire(ulong.MaxValue))).Kind);
        Assert.Equal(Retired(ulong.MaxValue), await connection.AcceptAsync(Release(ulong.MaxValue)));
        foreach (var id in new[] { ulong.MaxValue, 0UL, 1UL })
        {
            await ErrorAsync(SubmitAsync(), LatticeErrorEnum.ValidationFailed);

            async Task SubmitAsync() => await connection.AcceptAsync(Acquire(id, "second"));
        }

        await using var check = await master.Locks.AcquireExclusiveAsync("second", TimeSpan.Zero);
        connection.End();
    }

    [Theory(Skip = Planned)]
    [InlineData(LatticeLockModeEnum.Shared)]
    [InlineData(LatticeLockModeEnum.Exclusive)]
    public async Task A_queued_grant_targets_the_position_at_handoff_even_when_consumed_after_another_publication(
        LatticeLockModeEnum mode)
    {
        await using var master = await OpenAsync(new ControlledTime());
        var connection = Connect(master);
        var child = new LockPeer(master.Position.History);
        var local = await master.Locks.AcquireExclusiveAsync("team");
        var pending = child.Request(mode: mode, timeout: Bound);
        var grant = connection.AcceptAsync(await child.NextAsync()).AsTask();
        Assert.False(grant.IsCompleted);

        var clock = master.Parts!.Clock;
        clock.Publish(105);
        clock.Wake();
        await local.DisposeAsync();
        clock.Publish(106);
        clock.Wake();
        var reply = await grant.WaitAsync(Bound);
        Assert.Equal(new LockReply(LockReplyKindEnum.Granted, 1, clock.At(105)), reply);

        child.Apply(104);
        child.Client.Receive(reply);
        Assert.False(pending.IsCompleted);
        Assert.Null(await master.Locks.TryAcquireExclusiveAsync("team"));
        child.Apply(105);
        var handle = await pending.WaitAsync(Bound);
        Assert.NotNull(handle);
        Assert.Equal(mode, handle.Mode);
        var release = handle.DisposeAsync().AsTask();
        child.Client.Receive(await connection.AcceptAsync(await child.NextAsync()));
        await release.WaitAsync(Bound);
        connection.End();
    }

    [Theory(Skip = Planned)]
    [InlineData(Shared, true)]
    [InlineData(Shared, false)]
    [InlineData(LatticeLockModeEnum.Exclusive, true)]
    [InlineData(LatticeLockModeEnum.Exclusive, false)]
    public async Task A_still_queued_request_gets_busy_at_the_master_deadline_before_the_timer_is_delivered(
        LatticeLockModeEnum mode, bool tryOnly)
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var connection = Connect(master);
        var child = new LockPeer(master.Position.History);
        var local = await master.Locks.AcquireExclusiveAsync("team");
        var timeout = TimeSpan.FromSeconds(2);
        var tick = TimeSpan.FromTicks(1);
        var pending = child.Request(mode: mode, timeout: timeout, tryOnly: tryOnly);
        var request = await child.NextAsync();
        Assert.Equal(Acquire(1, mode: mode, timeout: timeout), request);
        var arms = time.ArmCount;
        var waiting = connection.AcceptAsync(request).AsTask();
        Assert.True(time.ArmCount > arms);

        time.Advance(timeout - tick);
        time.DeliverDueTimers();
        child.Advance(timeout - tick);
        Assert.False(waiting.IsCompleted);
        Assert.False(pending.IsCompleted);

        time.Advance(tick);
        child.Advance(tick);
        await local.DisposeAsync();
        var reply = await waiting.WaitAsync(Bound);
        Assert.Equal(new LockReply(LockReplyKindEnum.Busy, request.Id), reply);
        child.Client.Receive(reply);
        if (tryOnly)
        {
            Assert.Null(await pending.WaitAsync(Bound));
        }
        else
        {
            await ErrorAsync(pending, LatticeErrorEnum.LockAcquisitionTimeout);
        }

        time.DeliverDueTimers();
        Assert.False(child.Client.TryDequeue(out _));
        await using var next = await master.Locks.AcquireExclusiveAsync("team", TimeSpan.Zero);
        connection.End();
    }

    [Fact(Skip = Planned)]
    public async Task A_handoff_before_the_master_deadline_can_arrive_after_the_contention_allowance()
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var connection = Connect(master);
        var child = new LockPeer(master.Position.History);
        var local = await master.Locks.AcquireExclusiveAsync("team");
        var limit = TimeSpan.FromSeconds(2);
        var pending = child.Request(timeout: limit, tryOnly: true);
        var waiting = connection.AcceptAsync(await child.NextAsync()).AsTask();
        time.Advance(limit - TimeSpan.FromTicks(1));
        await local.DisposeAsync();
        var grant = await waiting.WaitAsync(Bound);
        Assert.Equal(LockReplyKindEnum.Granted, grant.Kind);
        child.Advance(limit + TimeSpan.FromTicks(1));
        Assert.False(pending.IsCompleted);
        child.Client.Receive(grant);
        var held = await pending.WaitAsync(Bound);
        Assert.NotNull(held);
        child.Client.End();
        connection.End();
        await held.DisposeAsync();
    }
}
