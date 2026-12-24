using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;

// Positions after a failover that lost commits (docs/decisions/session-consistency.md): a position belongs to the
// database when its leadership led it and ended at the position or after it. Nothing else is taken for a position of the
// data that the next master wrote in the place of the lost.
public sealed class LostPositionTests
{
    // The standby received the write at 1 and not those at 2 and 3. So the first leadership ends at 1, and 2, the first
    // position above its end, is refused by a node at 1, which has not reached it, and by one at 3, which has.
    [Theory(Skip = NotBuiltYet.Leadership)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_position_of_a_lost_commit_is_refused_at_once_before_and_after_the_next_master_passes_it(bool onAChild)
    {
        var store = new ControlledProvider();
        await using var earlier = await OpenMasterAsync(store);
        await earlier.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        var standby = store.Copy();
        var lost = await earlier.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
        await earlier.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));

        await using var master = await OpenMasterAsync(standby);
        await using var child = onAChild ? await OpenChildAsync(master) : null;
        var node = child ?? master;
        ExpectRefusedAtOnce(node, lost.Position);

        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(4, 8));
        var passed = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(5, 8));
        await node.WaitForPositionAsync(passed.Position);

        ExpectRefusedAtOnce(node, lost.Position);
    }

    // The last position the standby received is the end of its leadership and belongs to it. The position of the empty
    // database names no leadership, and ends where the first one began.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_position_from_before_the_loss_stays_valid_up_to_the_last_one_the_standby_received(bool onAChild)
    {
        var store = new ControlledProvider();
        await using var earlier = await OpenMasterAsync(store);
        var empty = earlier.Position;
        var kept = await earlier.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        var standby = store.Copy();
        await earlier.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));

        await using var master = await OpenMasterAsync(standby);
        await using var child = onAChild ? await OpenChildAsync(master) : null;
        var node = child ?? master;
        ExpectApplied(node, kept.Position);

        var next = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));
        await node.WaitForPositionAsync(next.Position);

        ExpectApplied(node, empty);
        ExpectApplied(node, kept.Position);
    }

    // Both opens took the same place in the order and started at the same position, so only the random half tells the
    // leaderships apart, and with them the two writes at 2. It keeps its place when its highest bit is set.
    [Fact(Skip = NotBuiltYet.Leadership)]
    public async Task Two_masters_that_open_the_same_stored_state_refuse_the_positions_of_each_other()
    {
        var store = new ControlledProvider();
        await using (var earlier = await OpenMasterAsync(store))
        {
            await earlier.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        }

        var standby = store.Copy();
        await using var first = await OpenMasterAsync(store, nonce: 0x8005_0005);
        await using var second = await OpenMasterAsync(standby, nonce: 6);
        var byFirst = await first.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
        var bySecond = await second.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));

        Assert.NotEqual(byFirst.Position, bySecond.Position);
        ExpectRefusedAtOnce(first, bySecond.Position);
        ExpectRefusedAtOnce(second, byFirst.Position);
    }

    [Fact(Skip = NotBuiltYet.Leadership)]
    public async Task The_engine_draws_another_random_half_at_every_open()
    {
        var store = new ControlledProvider();
        var drawn = new HashSet<uint>();
        for (var open = 0; open < 3; open++)
        {
            await using var master = await OpenMasterAsync(store);
            drawn.Add((uint)store.HeadAtOpen.Leaderships.Span[^1].Number);
        }

        Assert.Equal(3, drawn.Count);
    }

    // The child holds what the second master wrote. The first master's write at 2 has a position the child is at, and its
    // write at 3 one that the child passes during the wait: neither is what the child holds.
    [Fact(Skip = NotBuiltYet.Leadership)]
    public async Task A_child_waits_for_a_position_whose_leadership_it_does_not_know_until_the_deadline()
    {
        var store = new ControlledProvider();
        await using (var earlier = await OpenMasterAsync(store))
        {
            await earlier.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        }

        var standby = store.Copy();
        await using var first = await OpenMasterAsync(store, nonce: 5);
        var second = await first.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
        var third = await first.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));

        var waits = new ControlledTime();
        await using var master = await OpenMasterAsync(standby, nonce: 6);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
        await using var child = await OpenChildAsync(master, waits);

        await ExpectDeadlineAsync(child, waits, second.Position);
        await ExpectDeadlineAsync(child, waits, third.Position, meanwhile: async () =>
        {
            var passing = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));
            await Eventually.AtAsync(child, passing.Position);
        });
    }

    // The child holds what the second master wrote at 2, and lost that master before the wait for the first master's write at
    // 2, or during it.
    [Theory(Skip = NotBuiltYet.Leadership)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_that_lost_its_master_does_not_take_a_position_whose_leadership_it_does_not_know_for_one_it_applied(bool duringTheWait)
    {
        var store = new ControlledProvider();
        await using (var earlier = await OpenMasterAsync(store))
        {
            await earlier.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        }

        var standby = store.Copy();
        await using var first = await OpenMasterAsync(store, nonce: 5);
        var lost = await first.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
        await using var master = await OpenMasterAsync(standby, nonce: 6);
        await using var child = await OpenChildAsync(master);
        var waiting = duringTheWait ? child.WaitForPositionAsync(lost.Position, ReplicationNodes.BeyondTheBound).AsTask() : null;

        var passing = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
        await Eventually.AtAsync(child, passing.Position);
        await master.DisposeAsync();
        await Eventually.HoldsAsync(() => child.GetLocalStatus().Connection == LatticeConnectionStateEnum.Disconnected,
            "The child did not notice that its master closed.");

        var ended = await Assert.ThrowsAsync<LatticeException>(async () =>
            await (waiting ?? child.WaitForPositionAsync(lost.Position, ReplicationNodes.BeyondTheBound).AsTask()).WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, ended.Error);
    }

    // 1,001 masters wrote before this one, and the line keeps the last 1,000. The write of the first was not lost, but the
    // store no longer remembers its leadership.
    [Fact(Skip = NotBuiltYet.Leadership)]
    public async Task A_position_of_a_leadership_older_than_the_last_1000_is_refused_by_a_master_and_ends_at_the_deadline_on_a_child()
    {
        var (store, first) = await LedByAsync(LongestLine + 1);
        var waits = new ControlledTime();
        await using var master = await OpenMasterAsync(store);
        await using var child = await OpenChildAsync(master, waits);

        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
        ExpectRefusedAtOnce(master, first.Position);
        await ExpectDeadlineAsync(child, waits, first.Position);
    }
}
