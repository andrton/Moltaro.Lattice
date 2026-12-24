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
}
