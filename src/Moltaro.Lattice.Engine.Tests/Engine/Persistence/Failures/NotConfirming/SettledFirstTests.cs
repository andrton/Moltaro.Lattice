using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A told group is settled before anything else of this master goes to the store, and by its receipt alone, however old its
// ID is (LatticeDatabaseOptions.OperationRetention).
public sealed class SettledFirstTests
{
    // Not due before the first window has ended, and due before the second one does.
    private static readonly TimeSpan Interval = 1.5 * StoreWithStandby.Recovery;

    private static readonly TimeSpan Retention = new LatticeDatabaseOptions().OperationRetention;

    private readonly StoreWithStandby _store = new();

    // A group of refusals alone does not move the position, so no other commit of the master would be out of sequence. When
    // another window ends meanwhile, the check and the status go on waiting behind the group.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task A_store_that_confirms_again_is_asked_for_the_told_group_before_anything_else_that_is_due(bool refused, int windows)
    {
        await using var master = await _store.OpenAsync(interval: Interval);
        var pieces = master.Set<PieceSchema.Piece>();
        var stored = await pieces.InsertAsync(PieceSchema.Of(1, 8));
        _store.LoseStandby();
        var id = await _store.TellAsync(master, pieces.InsertAsync(PieceSchema.Of(refused ? 1 : 2, 4)).AsTask());
        var calls = _store.Provider.Calls.Count;

        // The check of the leadership, a rotation and a retirement are due, and somebody asks for the status of another ID.
        var waits = _store.TurnWaits;
        _store.Time.Advance(Retention + (3 * WriteCoordinator.GenerationDuration));
        _store.Time.DeliverDueTimers();
        _store.Leadership.Advance(Interval - StoreWithStandby.Recovery);
        _store.Leadership.DeliverDueTimers();
        var status = master.GetOperationStatusAsync(stored.OperationId).AsTask();
        await Eventually.HoldsAsync(() => _store.TurnWaits >= waits + 4, () => $"Of four, {_store.TurnWaits - waits} wait for the told group.");
        await _store.PassWindowsAsync(master, windows);
        Assert.Equal(calls, _store.Provider.Calls.Count);

        _store.ReturnStandby();
        var later = await _store.DriveToResultAsync(pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask());
        Assert.Equal(LatticeOperationStateEnum.Expired, (await status.WaitAsync(Bound)).State);
        var (call, ids) = _store.Provider.Calls[calls];
        Assert.Equal(StoreCallEnum.Lookup, call);
        Assert.Equal([id], ids);
        Assert.False(_store.Provider.CameOutOfSequence, "A commit did not begin where the store ended.");
        Assert.Equal(refused ? 2UL : 3UL, later.Position.Sequence);
        Assert.Equal(1, _store.Sends(id));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_told_write_is_published_or_given_back_although_its_id_expired_while_the_standby_was_away(bool reaches)
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby(reaches);
        var id = await _store.TellAsync(master, pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask());
        var calls = _store.Provider.Calls.Count;

        // The rotation and the retirement are due, and are refused when the window ends.
        _store.Time.Advance(2 * Retention);
        _store.Time.DeliverDueTimers();
        await _store.PassWindowsAsync(master, windows: 2);
        Assert.Equal(calls, _store.Provider.Calls.Count);

        _store.ReturnStandby();
        var later = await _store.DriveToResultAsync(pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        Assert.Equal(StoreCallEnum.Lookup, _store.Provider.Calls[calls].Call);
        Assert.Equal(reaches ? 2UL : 1UL, later.Position.Sequence);
        Assert.Equal(reaches ? 4 : null, pieces.Get(1L)?.Name.Length);

        // The ID itself gives no outcome any more, and nothing runs under it.
        Assert.Equal(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
        var repeat = await Assert.ThrowsAsync<LatticeException>(() => pieces.InsertAsync(PieceSchema.Of(1, 4), id).AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.OperationExpired, repeat.Error);
        Assert.Equal(later.Position, master.Position);
        Assert.Equal(1, _store.Sends(id));
    }

    // A child gives a new write the generation its master told it last, which has expired by then. With a told group, and
    // with nothing but what the master does by itself.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_first_new_write_of_a_child_is_taken_once_the_standby_is_back_although_it_was_away_longer_than_ids_last(bool told)
    {
        await using var master = await _store.OpenAsync(listens: true, interval: Interval);
        await using var child = await _store.OpenChildAsync(master);
        var before = child.Forwarder!.Generation;
        _store.LoseStandby();
        if (told)
        {
            await _store.TellAsync(master, master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask());
        }
        else
        {
            _store.Disconnect();
        }

        _store.Time.Advance(2 * Retention);
        _store.Time.DeliverDueTimers();
        await _store.PassWindowsAsync(master, windows: 1);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(before, child.Forwarder.Generation);

        // The clock of the generations stands still from here, so the master does not begin a new one by the time.
        _store.ReturnStandby();
        if (!told)
        {
            // Nothing but the check of the leadership goes to the store now.
            _store.Leadership.Advance(Interval);
            _store.Leadership.DeliverDueTimers();
        }

        await _store.DriveAsync(() => child.Forwarder.Generation > before, "The child was not told of a new generation.");
        var write = await _store.DriveToResultAsync(child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        Assert.Equal(told ? 2UL : 1UL, write.Position.Sequence);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }
}
