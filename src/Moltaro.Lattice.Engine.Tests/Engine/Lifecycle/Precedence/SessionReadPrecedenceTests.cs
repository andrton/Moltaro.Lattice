using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Replication.Forwarding.ForwardPayload;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;

// The precedence of the outcomes of a read with a session (GetAsync), whose wait for the position of the
// session ranks its conditions as a wait for a position does (PositionWaitPrecedenceTests): at the call,
// cancelled over Closed over Faulted over a session of another history over a position reached over the
// loss of the master. The registered wait of such a read is the wait of the position clock that those
// tests state.
public sealed class SessionReadPrecedenceTests
{
    [Fact]
    public async Task A_read_with_a_cancelled_token_reports_its_token_on_a_faulted_instance()
    {
        await using var master = await PieceSchema.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var inserted = await pieces.InsertAsync(PieceSchema.Of(1, name: 8));
        await MasterFault.FaultAsync(master, id: 2);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var reading = pieces.GetAsync(1L, new LatticeSession(inserted.Position), cancellation.Token).AsTask();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(Bound));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
    }

    [Fact(Skip = LifecycleNotBuilt.Reason)]
    public async Task A_read_with_a_session_of_another_history_reports_Unavailable_on_a_faulted_instance()
    {
        await using var master = await PieceSchema.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var inserted = await pieces.InsertAsync(PieceSchema.Of(1, name: 8));
        var foreign = new LatticeSession(PositionOf(HistoryOf(inserted.Position) == 1 ? 2UL : 1UL, 1));
        await MasterFault.FaultAsync(master, id: 2);

        var reading = pieces.GetAsync(1L, foreign).AsTask();

        var refused = await Assert.ThrowsAsync<LatticeException>(() => reading.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    [Fact]
    public async Task A_read_whose_session_the_child_has_reached_returns_its_entity_after_the_child_lost_its_master()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var inserted = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
        await child.WaitForPositionAsync(inserted.Position, Bound);

        // The close of a master waits for its child to end the connection, which the child does only
        // once it has marked itself without a master.
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        var lost = child.WaitForPositionAsync(PositionOf(HistoryOf(inserted.Position), PositionSequence.Of(inserted.Position) + 1), Bound).AsTask();
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, (await Assert.ThrowsAsync<LatticeException>(() => lost.WaitAsync(Bound))).Error);

        var read = await child.Set<PieceSchema.Piece>().GetAsync(1L, new LatticeSession(inserted.Position)).AsTask().WaitAsync(Bound);

        Assert.Equal(1L, read.Entity?.Id);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
    }
}
