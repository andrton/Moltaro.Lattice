using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;

// The places that give out a position beside the result of a write. Each names the leadership that wrote the position, which
// is an earlier one than the master's until the master writes.
public sealed class NamedPositionTests
{
    [Fact(Skip = NotBuiltYet.Leadership)]
    public async Task The_status_of_a_node_reports_its_position_as_the_write_that_reached_it_did()
    {
        var store = new ControlledProvider();
        var earlier = await WriteAsync(store);

        await using var master = await OpenMasterAsync(store);
        await using var child = await OpenChildAsync(master);
        Assert.Equal(earlier.Position, master.GetLocalStatus().Position);
        Assert.Equal(earlier.Position, child.GetLocalStatus().Position);

        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
        await child.WaitForPositionAsync(written.Position);

        Assert.NotEqual(earlier.Position.Leadership, written.Position.Leadership);
        Assert.Equal(written.Position, master.GetLocalStatus().Position);
        Assert.Equal(written.Position, child.GetLocalStatus().Position);
    }

    // A relay replaces the reply of the master with a refusal that carries a committed position, as it does when the write was
    // committed and could not be answered with its result.
    [Fact(Skip = NotBuiltYet.Leadership)]
    public async Task A_refusal_of_the_master_reaches_a_caller_of_the_child_with_the_position_as_its_write_reported_it()
    {
        var store = new ControlledProvider();
        var committed = await WriteAsync(store);
        await using var master = await OpenMasterAsync(store);
        var refusal = ForwardPayload.Refusal(LatticeErrorEnum.Unavailable, "Refused.", limit: null, operationIndex: null, committed.Position);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame => frame.Kind == ForwardPayload.WriteReply
            ? ForwardPayload.Frames(ForwardPayload.WriteReply, frame.CorrelationId, frame.StreamSequence, refusal)
            : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);

        var refused = await Assert.ThrowsAsync<LatticeException>(async () => await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)));

        Assert.NotEqual(0, committed.Position.Leadership);
        Assert.Equal(committed.Position, refused.CommittedPosition);
    }

    private static async Task<LatticeWriteResult> WriteAsync(ControlledProvider store)
    {
        await using var master = await OpenMasterAsync(store);

        return await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
    }
}
