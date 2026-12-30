using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Batches.BatchSchema;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

public sealed class LockVisibilityTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_grant_at_105_waits_for_the_child_at_104_to_apply_the_write_and_indexes(bool shared, bool batch)
    {
        await using var master = await OpenMasterAsync(BatchSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var source = master.Set<Item>();
        await InsertBeforeAsync(source);
        for (var index = 7; index < 104; index++)
        {
            await source.DeleteAsync(900L + index);
        }

        Assert.Equal(104UL, master.Position.Sequence);
        await using var left = await OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var delay = new DelayedTransactions();
        await using var relay = FrameRelay.Start(master.ListenUri!, delay.Pass);
        var time = new ControlledTime();
        await using var right = await OpenChildAsync(relay.Address, new EngineTestInputs { PositionWaitTime = time });
        var items = right.Set<Item>();
        await using (await left.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound))
        {
            if (batch)
            {
                using var changes = Members(left);
                await changes.CommitAsync();
            }
            else
            {
                await left.Set<Item>().ReplaceAsync(Of(1, "new", 2)).AsTask().WaitAsync(Bound);
            }
        }

        var atGrant = master.Position;
        Assert.Equal(105UL, atGrant.Sequence);
        var before = time.ArmCount;
        var pending = shared
            ? right.Locks.TryAcquireSharedAsync(Team).AsTask()
            : right.Locks.TryAcquireExclusiveAsync(Team).AsTask();
        await Eventually.HoldsAsync(() => time.ArmCount > before, "The child did not begin its position wait.");
        var frame = Assert.Single(relay.ToChild, frame => IsReply(frame, LockReplyKindEnum.Granted));
        Assert.Equal(atGrant, LockCodec.ReadReply(frame.Payload, LeadershipLine.Empty).Position);
        Assert.False(pending.IsCompleted);
        Assert.Null(await left.Locks.TryAcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound));
        Assert.Equal(104UL, right.Position.Sequence);
        Assert.Equal("old", items.Get(1L)!.Tag);
        Assert.Empty(items.Index("ByTag").Find(IndexKey.Equal("new")));

        await source.DeleteAsync(2000L);
        delay.Release();
        await using var wake = await right.Locks.AcquireSharedAsync("other").AsTask().WaitAsync(Bound);
        var granted = await pending.WaitAsync(Bound);
        Assert.NotNull(granted);
        await using (granted)
        {
            Assert.True(right.Position.Sequence >= atGrant.Sequence);
            Assert.Equal("new", items.Get(1L)!.Tag);
            Assert.Equal(batch ? "new" : "old", items.Get(2L)!.Tag);
            Assert.Equal(batch ? InNewTag : new long[] { 1 }, items.Index("ByTag").Find(IndexKey.Equal("new")).Select(item => item.Id));
            Assert.Equal(batch, items.Get(3L) is null);
        }
    }

    [Fact]
    public async Task The_first_owner_returns_with_the_batch_and_its_index_at_105_before_any_later_publication()
    {
        await using var master = await OpenMasterAsync(BatchSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var source = master.Set<Item>();
        await InsertBeforeAsync(source);
        for (var index = 7; index < 104; index++)
        {
            await source.DeleteAsync(900L + index);
        }

        var delay = new DelayedTransactions();
        await using var relay = FrameRelay.Start(master.ListenUri!, delay.Pass);
        var time = new ControlledTime();
        await using var child = await OpenChildAsync(relay.Address, new EngineTestInputs { PositionWaitTime = time });
        var items = child.Set<Item>();
        await using (await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound))
        {
            using var batch = Members(master);
            await batch.CommitAsync();
        }

        var target = master.Position;
        Assert.Equal(105UL, target.Sequence);
        var arms = time.ArmCount;
        var pending = child.Locks.AcquireSharedAsync(Team).AsTask();
        await Eventually.HoldsAsync(() => time.ArmCount > arms, "The child never began its position wait.");
        var grant = Assert.Single(relay.ToChild, frame => IsReply(frame, LockReplyKindEnum.Granted));
        Assert.Equal(target, LockCodec.ReadReply(grant.Payload, LeadershipLine.Empty).Position);
        Assert.Equal(104UL, child.Position.Sequence);
        Assert.False(pending.IsCompleted);

        delay.Release();
        // Wake the relay, but do not use another completed call to establish visibility.
        var wake = child.Locks.AcquireSharedAsync("other").AsTask();
        await using var read = await pending.WaitAsync(Bound);
        Assert.Equal(target, child.Position);
        Assert.Equal("new", items.Get(1L)!.Tag);
        Assert.Equal("new", items.Get(2L)!.Tag);
        Assert.Null(items.Get(3L));
        Assert.Null(items.Get(4L));
        Assert.Equal("new", items.Get(11L)!.Tag);
        Assert.Equal("new", items.Get(12L)!.Tag);
        Assert.Equal(InNewTag, items.Index("ByTag").Find(IndexKey.Equal("new")).Select(item => item.Id));
        await using var other = await wake.WaitAsync(Bound);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("timeout")]
    [InlineData("cut")]
    public async Task Losing_a_grant_during_application_never_delivers_an_invisible_owner(string outcome)
    {
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var delay = new DelayedTransactions();
        await using var relay = FrameRelay.Start(master.ListenUri!, delay.Pass);
        var time = new ControlledTime();
        var options = ChildOptions(relay.Address);
        await using var child = await OpenChildAsync(options, new EngineTestInputs { PositionWaitTime = time });
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        using var cancel = new CancellationTokenSource();
        var before = time.ArmCount;
        var pending = child.Locks.AcquireExclusiveAsync(Team, cancel.Token).AsTask();
        await Eventually.HoldsAsync(() => time.ArmCount > before, "The position wait never started.");
        Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
        Assert.False(pending.IsCompleted);

        if (outcome == "cut")
        {
            relay.Cut();
            await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
            await DisconnectedAsync(child);
        }
        else
        {
            if (outcome == "cancel")
            {
                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));
            }
            else
            {
                Advance(time, options.SynchronizationTimeout);
                await ErrorAsync(pending, LatticeErrorEnum.SynchronizationTimeout);
            }

            var request = Assert.Single(relay.FromChild, frame =>
                frame.Kind == Request && LockCodec.ReadRequest(frame.Payload).Kind == LockRequestKindEnum.Cancel);
            Assert.Equal(1UL, LockCodec.ReadRequest(request.Payload).Id);
            Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        }

        await using var next = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
    }
}
