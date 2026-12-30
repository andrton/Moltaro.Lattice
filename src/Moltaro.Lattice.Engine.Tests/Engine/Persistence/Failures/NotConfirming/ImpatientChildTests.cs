using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A child whose LatticeDatabaseOptions.SlowPeerTimeout passes before its master answers: it tells the caller itself and
// connects again.
public sealed class ImpatientChildTests
{
    private static readonly TimeSpan SlowPeer = TimeSpan.FromSeconds(5);

    private readonly StoreWithStandby _store = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_that_gave_up_waiting_goes_on_from_its_position_and_the_id_gives_the_outcome_of_the_store_once_the_standby_is_back(bool reaches)
    {
        var delivery = new ControlledTime();
        await using var master = await _store.OpenAsync(listens: true);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await _store.OpenChildAsync(master, link.Address, SlowPeer, delivery);
        var pieces = child.Set<PieceSchema.Piece>();
        _store.LoseStandby(reaches);
        var write = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        var id = _store.LastId;
        await _store.NotConfirmedAsync();

        await delivery.AdvanceOnceArmedAsync(SlowPeer, SlowPeer);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, id);
        await Returning.ResumedAsync(child, link);
        await _store.PassWindowsAsync(master, windows: 1);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(8, pieces.Get(1L)?.Name.Length);
        Assert.Null(pieces.Get(2L));
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await child.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);

        _store.ReturnStandby();
        var next = await _store.DriveToResultAsync(pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask());
        Assert.Equal(reaches ? 3UL : 2UL, next.Position.Sequence);
        var status = await child.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
        Assert.Equal(reaches ? LatticeOperationStateEnum.Committed : LatticeOperationStateEnum.Unknown, status.State);
        Assert.Equal(reaches ? 4 : null, pieces.Get(2L)?.Name.Length);
        Assert.Equal(2, link.Passes.Count);
        Assert.Equal(1, _store.Sends(id));
    }
}
