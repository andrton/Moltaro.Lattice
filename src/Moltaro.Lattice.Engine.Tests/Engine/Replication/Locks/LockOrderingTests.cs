using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

public sealed class LockOrderingTests
{
    [Fact]
    public async Task A_child_and_its_peer_share_the_master_queue_and_advance_a_whole_reader_group()
    {
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { OperationTime = time });
        await using var left = await OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        await using var right = await OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var first = await left.Locks.AcquireSharedAsync(Team);
        var second = await left.Locks.AcquireSharedAsync(Team);
        var writer = await QueueAsync(right, time);
        var one = await QueueAsync(left, time, shared: true);
        var two = await QueueAsync(right, time, shared: true);
        var last = await QueueAsync(left, time);
        Assert.Null(await left.Locks.TryAcquireSharedAsync(Team));
        Assert.Null(await right.Locks.TryAcquireExclusiveAsync(Team));
        await using var other = await left.Locks.AcquireExclusiveAsync("Department:42", TimeSpan.Zero);
        await first.DisposeAsync();
        Assert.False(writer.IsCompleted);
        Assert.False(one.IsCompleted);
        await second.DisposeAsync();
        var edit = await writer.WaitAsync(Bound);
        Assert.False(one.IsCompleted);
        Assert.False(two.IsCompleted);
        Assert.Null(await right.Locks.TryAcquireExclusiveAsync(Team));
        await edit.DisposeAsync();

        var readers = await Task.WhenAll(one, two).WaitAsync(Bound);
        await readers[0].DisposeAsync();
        Assert.False(last.IsCompleted);
        await readers[1].DisposeAsync();
        await using var final = await last.WaitAsync(Bound);
        Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
        Advance(time, 2 * Bound);
        Assert.Null(await right.Locks.TryAcquireSharedAsync(Team));
        Assert.False(final.LockLostToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_writer_leaving_the_front_or_middle_does_not_hold_back_eligible_readers(bool cancelFront, bool cancelMiddle)
    {
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { OperationTime = time });
        await using var child = await OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        await using var existing = await master.Locks.AcquireSharedAsync(Team);
        using var cancel = new CancellationTokenSource();
        var timeout = TimeSpan.FromSeconds(3);
        var first = await WriterAsync(cancelFront);
        var before = await QueueAsync(child, time, shared: true);
        var middle = await WriterAsync(cancelMiddle);
        var after = await QueueAsync(child, time, shared: true);
        Advance(time, timeout - Tick);
        Assert.False(first.IsCompleted);
        Assert.False(middle.IsCompleted);
        await cancel.CancelAsync();
        var withdrawn = cancelFront ? first : middle;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => withdrawn.WaitAsync(Bound));
        if (cancelFront)
        {
            await before.WaitAsync(Bound);
        }
        else
        {
            Assert.False(before.IsCompleted);
        }

        Assert.False(after.IsCompleted);
        Advance(time, Tick);
        await ErrorAsync(cancelFront ? middle : first, LatticeErrorEnum.LockAcquisitionTimeout);
        await using var earlier = await before.WaitAsync(Bound);
        await using var later = await after.WaitAsync(Bound);

        async Task<Task<ILatticeLockHandle>> WriterAsync(bool cancellable)
        {
            var arms = time.ArmCount;
            var request = child.Locks.AcquireExclusiveAsync(Team, timeout, cancellable ? cancel.Token : default).AsTask();
            await Eventually.HoldsAsync(() => time.ArmCount > arms, "The writer did not reach the master queue.");
            return request;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_blocked_try_uses_the_master_clock_and_expires_before_a_late_timer(bool shared)
    {
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { OperationTime = time });
        await using var child = await OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var local = await master.Locks.AcquireExclusiveAsync(Team);
        var arms = time.ArmCount;
        var timeout = TimeSpan.FromSeconds(7);
        var pending = shared
            ? child.Locks.TryAcquireSharedAsync(Team, timeout).AsTask()
            : child.Locks.TryAcquireExclusiveAsync(Team, timeout).AsTask();
        await Eventually.HoldsAsync(() => time.ArmCount > arms, "The try did not reach the master queue.");
        Advance(time, timeout - Tick);
        Assert.False(pending.IsCompleted);
        time.Advance(Tick);
        await local.DisposeAsync();
        Assert.Null(await pending.WaitAsync(Bound));
        await using var next = await child.Locks.AcquireExclusiveAsync(Team, TimeSpan.Zero);
    }

    [Fact]
    public async Task Closing_a_master_invalidates_a_holder_and_its_pending_request_on_the_same_child()
    {
        var time = new ControlledTime();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { OperationTime = time });
        await using var child = await OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var held = await child.Locks.AcquireExclusiveAsync(Team);
        var lost = held.LockLostToken;
        var waiting = await QueueAsync(child, time, shared: true);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await ErrorAsync(waiting, LatticeErrorEnum.Unavailable);
        await DisconnectedAsync(child);
        Assert.True(lost.IsCancellationRequested);
        await held.DisposeAsync().AsTask().WaitAsync(Bound);
        await ErrorAsync(child.Locks.TryAcquireSharedAsync(Team).AsTask(), LatticeErrorEnum.Unavailable);
        await child.CloseAsync().AsTask().WaitAsync(Bound);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => child.Locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound));
    }
}
