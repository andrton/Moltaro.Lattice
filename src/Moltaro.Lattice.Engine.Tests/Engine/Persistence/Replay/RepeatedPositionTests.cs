using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Replay;

// A repeat is answered from the receipt of its original, and the receipt outlives the master that wrote it: the position
// it reports names the leadership that wrote it, not the one that answers.
public sealed class RepeatedPositionTests
{
    [Theory(Skip = NotBuiltYet.Leadership)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_after_a_restart_reports_the_position_of_its_original(bool throughAChild)
    {
        var store = new ControlledProvider();
        LatticeWriteResult original;
        await using (var earlier = await OpenMasterAsync(store))
        {
            original = await earlier.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        }

        await using var master = await OpenMasterAsync(store);
        await using var child = throughAChild ? await OpenChildAsync(master) : null;
        var node = child ?? master;
        var later = await node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));

        var repeated = await node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8), original.OperationId);
        var status = await node.GetOperationStatusAsync(original.OperationId);

        Assert.NotEqual(later.Position.Leadership, original.Position.Leadership);
        Assert.Equal(original, repeated);
        Assert.Equal(original, status.Result);
        ExpectApplied(node, repeated.Position);
    }

    // 1,001 masters wrote before this one, and the line keeps the last 1,000. The receipt outlived the entry of the first, so
    // the repeat no longer says who wrote its position; it lies before the first entry, and the node has the write.
    [Theory(Skip = NotBuiltYet.Leadership)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_whose_leadership_was_cut_from_the_line_reports_leadership_0_and_a_wait_for_it_is_done(bool throughAChild)
    {
        var (store, original) = await LedByAsync(LongestLine + 1);
        await using var master = await OpenMasterAsync(store);
        await using var child = throughAChild ? await OpenChildAsync(master) : null;
        var node = child ?? master;

        var repeated = await node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8), original.OperationId);

        Assert.NotEqual(0, original.Position.Leadership);
        Assert.Equal(new LatticePosition(original.Position.History, leadership: 0, original.Position.Sequence), repeated.Position);
        ExpectApplied(node, repeated.Position);
    }
}
