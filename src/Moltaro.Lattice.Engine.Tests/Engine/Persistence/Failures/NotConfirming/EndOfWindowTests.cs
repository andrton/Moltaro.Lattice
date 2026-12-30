using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A window is one storage recovery wait (LatticeDatabaseOptions.PersistenceRecoveryTimeout) from the first failure. One in
// which the store answered that it does not confirm ends with the master Ready: a write that may be in the store is told
// so, one that is not is refused, and reads go on.
public sealed class EndOfWindowTests
{
    private readonly StoreWithStandby _store = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_write_that_may_be_in_the_store_is_told_so_at_the_end_of_the_window_and_the_master_and_its_child_go_on_serving_what_was_confirmed(bool reaches)
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var stored = await Upsert(master, 1, name: 8).WaitAsync(Bound);
        await child.WaitForPositionAsync(stored.Position, Bound).AsTask().WaitAsync(Bound);

        _store.LoseStandby(reaches);
        var write = Upsert(master, 1, name: 4);
        var waited = await _store.DriveAsync(write);

        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, _store.LastId);
        Assert.InRange(waited, StoreWithStandby.Recovery, StoreWithStandby.Recovery + StoreWithStandby.Step);
        ExpectConfirmedOnly();
        await _store.PassWindowsAsync(master, windows: 2);
        ExpectConfirmedOnly();

        void ExpectConfirmedOnly()
        {
            foreach (var node in new[] { master, child })
            {
                Assert.Equal(LatticeDatabaseStateEnum.Ready, node.State);
                Assert.Equal(8, node.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
                Assert.Equal(stored.Position, node.Position);
            }
        }
    }

    [Fact]
    public async Task A_write_of_which_nothing_was_sent_is_refused_at_the_end_of_the_window_and_everything_it_took_is_given_back()
    {
        await using var master = await _store.OpenAsync();
        await Upsert(master, 1, name: 4).WaitAsync(Bound);
        await master.Set<PieceSchema.Piece>().DeleteAsync(1L).AsTask().WaitAsync(Bound);
        master.DrainRetired();
        var charged = master.Budget.Charged;

        _store.LoseStandby();
        _store.Disconnect();
        var write = Upsert(master, 1, name: 4);
        var id = _store.LastId;
        await _store.DriveToFailureAsync(write, LatticeErrorEnum.Unavailable, id);

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        master.DrainRetired();
        Assert.Equal(charged, master.Budget.Charged);
        Assert.Equal(0, master.Counters.QueuedWrites);

        _store.ReturnStandby();
        var next = await _store.DriveToResultAsync(Upsert(master, 1, name: 5));
        Assert.Equal(3UL, next.Position.Sequence);
        Assert.Equal(5, master.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        Assert.Equal(1, _store.Sends(id));
        Assert.False(_store.Provider.Receipts.ContainsKey(id));
    }

    [Fact]
    public async Task A_write_that_comes_after_a_window_has_ended_is_refused_at_the_end_of_the_next_one_and_never_runs()
    {
        await using var master = await _store.OpenAsync();
        _store.LoseStandby();
        var told = Upsert(master, 1, name: 4);
        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, _store.LastId);

        var later = Upsert(master, 2, name: 4);
        var id = _store.LastId;
        var waited = await _store.DriveAsync(later);
        await FailureAsync(later, LatticeErrorEnum.Unavailable, id);
        Assert.InRange(waited, TimeSpan.Zero, StoreWithStandby.Recovery + StoreWithStandby.Step);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        _store.ReturnStandby();
        var next = await _store.DriveToResultAsync(Upsert(master, 3, name: 4));
        Assert.Equal(2UL, next.Position.Sequence);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
        Assert.Equal(0, _store.Sends(id));
    }

    // The master marks what has expired in one transaction and removes it in another, over which the standby goes away.
    [Fact]
    public async Task The_removal_of_expired_receipts_ends_with_the_window_and_is_made_when_the_master_does_it_again()
    {
        await using var master = await _store.OpenAsync();
        var old = await Upsert(master, 1, name: 4).WaitAsync(Bound);
        _store.Time.Advance(new LatticeDatabaseOptions().OperationRetention + (3 * WriteCoordinator.GenerationDuration));
        var recent = await Upsert(master, 2, name: 4).WaitAsync(Bound);
        var removing = _store.Provider.Removing!;
        _store.Provider.Removing = (generation, token) =>
        {
            _store.Provider.Removing = removing;
            _store.LoseStandby();
            _store.Disconnect();
            return removing(generation, token);
        };

        await _store.DriveToFailureAsync(master.RetireReceiptsAsync(), LatticeErrorEnum.Unavailable, id: default);
        Assert.True(_store.Answers > 0, "The removal ended before the store was asked again.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal([old.OperationId, recent.OperationId], _store.Provider.Receipts.Keys);

        _store.ReturnStandby();
        Assert.Equal(1, await _store.DriveToResultAsync(master.RetireReceiptsAsync()));
        Assert.Equal([recent.OperationId], _store.Provider.Receipts.Keys);
    }

    // As when PersistenceRecoveryTimeout is shorter than PersistenceAttemptTimeout: a server answers a commit that waits for
    // its standby only when the commit is cancelled.
    [Fact]
    public async Task A_window_in_which_the_store_answers_only_because_the_window_ended_ends_with_the_master_Ready()
    {
        await using var master = await _store.OpenAsync();
        _store.LoseStandby(reaches: true, waits: true);
        var write = Upsert(master, 1, name: 4);
        await Eventually.HoldsAsync(() => _store.Provider.Confirmations > 0, "The master did not try to take its store back.");
        Assert.Equal(0, _store.Answers);

        await _store.Leadership.AdvanceOnceArmedAsync(StoreWithStandby.Recovery, StoreWithStandby.Recovery);
        await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, _store.LastId);
        Assert.Equal(1, _store.Answers);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        _store.ReturnStandby();
        await _store.DriveAsync(() => master.Set<PieceSchema.Piece>().Get(1L) is not null, "The write in the store was not published.");
    }

    [Fact]
    public async Task A_window_in_which_the_store_said_once_that_it_does_not_confirm_ends_with_the_master_Ready_although_the_store_was_not_reached_again()
    {
        await using var master = await _store.OpenAsync();
        _store.LoseStandby();
        var write = Upsert(master, 1, name: 4);
        await _store.NotConfirmedAsync();
        _store.BecomeUnreachable();

        // What the caller gets says why the window ended so, not that the store could not be reached after it had answered.
        var told = await _store.DriveToFailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, _store.LastId);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        _store.ExpectAnswerNamed(told);
    }

    private static Task<LatticeWriteResult> Upsert(EngineDatabase node, long id, int name) =>
        node.Set<PieceSchema.Piece>().UpsertAsync(PieceSchema.Of(id, name)).AsTask();
}
