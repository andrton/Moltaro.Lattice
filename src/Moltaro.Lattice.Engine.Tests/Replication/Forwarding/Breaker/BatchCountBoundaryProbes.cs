using Moltaro.Lattice.Engine.Tests.Engine.Replication;

namespace Moltaro.Lattice.Engine.Tests.Replication.Forwarding.Breaker;

// A forwarded batch of one delete that announces a count of members at a boundary: none, one more than it holds,
// the largest positive Int32, and counts that read as negative. The batch is not valid, so the connection ends with
// no reply and nothing is executed, and the master gives back all it charged for the request. The count it holds is
// executed.
public sealed class BatchCountBoundaryProbes
{
    [Theory]
    [InlineData(0u)]
    [InlineData(2u)]
    [InlineData((uint)int.MaxValue)]
    [InlineData(0x8000_0000u)]
    [InlineData(uint.MaxValue)]
    public async Task A_batch_that_announces_a_count_at_a_boundary_ends_the_connection_executes_nothing_and_gives_back_its_charge(uint count)
    {
        await using var master = await LoadedPeer.OpenMasterAsync();
        var handshake = await Handshake.RecordSettledAsync(master);
        var revision = LoadedPeer.RevisionOfCode(master);
        var charged = master.Budget.Charged;
        using var child = await LoadedPeer.ConnectAsync(master, handshake);

        await child.SendRequestAsync(1, ForwardPayload.BatchRequest([(ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf("code"), [])], count: count));

        Assert.Null(await child.ReceiveReplyOrTheEndAsync(1));
        Assert.Equal(revision, LoadedPeer.RevisionOfCode(master));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        await Eventually.HoldsAsync(() => master.Budget.Charged == charged,
            $"The master holds {master.Budget.Charged} bytes after the connection ended, {charged} before it.");
    }

    [Fact]
    public async Task A_batch_that_announces_the_one_member_it_holds_is_executed()
    {
        await using var master = await LoadedPeer.OpenMasterAsync();
        using var child = await LoadedPeer.ConnectAsync(master);

        await child.SendRequestAsync(1, ForwardPayload.BatchRequest([(ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf("code"), [])], count: 1));

        Assert.NotNull(await child.ReceiveReplyOrTheEndAsync(1));
        Assert.Null(LoadedPeer.RevisionOfCode(master));
    }
}
