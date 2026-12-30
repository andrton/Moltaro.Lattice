using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// Every new write that waits when a window ends in which the store did not confirm is refused with Unavailable, whatever it
// waits for, and never runs, also once the standby is back.
public sealed class WaitingWritesTests
{
    private readonly StoreWithStandby _store = new();

    [Fact]
    public async Task Writes_that_wait_for_the_store_or_for_another_write_of_their_entity_are_refused_on_the_master_and_through_a_child()
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby();
        var told = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var toldId = _store.LastId;
        await _store.NotConfirmedAsync();

        // Prepared; behind the prepared one; behind the one that was sent; a batch over both; and looked up first.
        var waiting = new List<(Task<LatticeWriteResult> Write, LatticeOperationId Id)>();
        Add(pieces.InsertAsync(PieceSchema.Of(2, 4)));
        Add(pieces.UpsertAsync(PieceSchema.Of(2, 5)));
        Add(pieces.UpsertAsync(PieceSchema.Of(1, 5)));
        using var batch = master.CreateWriteBatch();
        batch.Upsert(PieceSchema.Of(1, 6));
        batch.Upsert(PieceSchema.Of(3, 6));
        Add(batch.CommitAsync());
        Add(child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(4, 4)));
        await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == 6, "The write of the child did not reach the master.");

        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, toldId);
        foreach (var (write, id) in waiting)
        {
            await FailureAsync(write, LatticeErrorEnum.Unavailable, id);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        _store.ReturnStandby();
        await _store.DriveAsync(() => pieces.Get(1L) is not null, "The write in the store was not published.");
        Assert.Equal(4, pieces.Get(1L)!.Name.Length);
        for (var key = 2L; key <= 4; key++)
        {
            Assert.Equal(key, (long)(await pieces.InsertAsync(PieceSchema.Of(key, 7)).AsTask().WaitAsync(Bound)).Position.Sequence);
        }

        Assert.All(waiting, refused => Assert.Equal(0, _store.Sends(refused.Id)));
        Assert.All(waiting, refused => Assert.False(_store.Provider.Receipts.ContainsKey(refused.Id)));

        void Add(ValueTask<LatticeWriteResult> write) => waiting.Add((write.AsTask(), _store.LastId));
    }

    [Fact]
    public async Task A_write_that_waits_for_room_among_the_writes_the_master_takes_at_once_is_refused_and_every_place_is_free_again_afterwards()
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby();
        var told = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var toldId = _store.LastId;
        await _store.NotConfirmedAsync();
        var admitted = Enumerable.Range(2, CommitGroup.MaxOperations - 1)
            .Select(id => pieces.InsertAsync(PieceSchema.Of(id, 4)).AsTask()).ToArray();
        var given = _store.WritesWithId;
        var waiting = pieces.InsertAsync(PieceSchema.Of(100, 4)).AsTask();
        Assert.Equal(given, _store.WritesWithId);

        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, toldId);
        await FailureAsync(waiting, LatticeErrorEnum.Unavailable, id: default);
        foreach (var write in admitted)
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        _store.ReturnStandby();
        await _store.DriveAsync(() => pieces.Get(1L) is not null, "The write in the store was not published.");
        Assert.Null(pieces.Get(2L));
        Assert.Null(pieces.Get(100L));
        Assert.Single(_store.Provider.Journal);

        // A full group is admitted at once again.
        using var held = new HeldEngineCallback();
        _store.Provider.Committing = _ => held.HoldAsync();
        var again = Enumerable.Range(2, CommitGroup.MaxOperations).Select(id => pieces.InsertAsync(PieceSchema.Of(id, 4)).AsTask()).ToArray();
        Assert.Equal(CommitGroup.MaxOperations, master.Counters.QueuedWrites);
        held.Release();
        await Task.WhenAll(again).WaitAsync(Bound);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_write_that_waits_for_a_unique_value_of_a_sent_write_is_refused_and_the_value_belongs_to_whom_the_store_says(bool reaches)
    {
        await using var master = await _store.OpenAsync(UniqueSchema.Schema);
        var accounts = master.Set<UniqueSchema.Account>();
        _store.LoseStandby(reaches);
        var told = accounts.InsertAsync(UniqueSchema.Of(1, "ann")).AsTask();
        var toldId = _store.LastId;
        await _store.NotConfirmedAsync();
        var waiting = accounts.InsertAsync(UniqueSchema.Of(2, "ann")).AsTask();
        var waitingId = _store.LastId;

        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, toldId);
        await FailureAsync(waiting, LatticeErrorEnum.Unavailable, waitingId);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        _store.ReturnStandby();
        var again = accounts.InsertAsync(UniqueSchema.Of(2, "ann")).AsTask();
        await _store.DriveAsync(again);
        if (reaches)
        {
            await UniqueSchema.ExpectTakenAsync("ByLogin", again);
        }
        else
        {
            Assert.True((await again).Changed);
        }

        Assert.Equal([reaches ? 1L : 2L], UniqueSchema.OwnersOf(accounts, "ann"));
        Assert.Equal(0, _store.Sends(waitingId));
    }

    // The first of the two waits for the memory of the prepared writes, and holds back every later one.
    [Fact]
    public async Task Writes_that_wait_for_memory_are_refused_because_of_the_store_and_not_for_memory()
    {
        const int Room = 32 * 1024;
        await using var master = await _store.OpenAsync(fourSegments: true);
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby();
        var told = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var toldId = _store.LastId;
        await _store.NotConfirmedAsync();

        using (LeaveAbout(master, Room, out _))
        {
            var waits = RefusedWriteWait.Begins(master);
            var large = pieces.InsertAsync(PieceSchema.Patterned(2, 100_000)).AsTask();
            var largeId = _store.LastId;
            await RefusedWriteWait.ExpectWaitingAsync(waits, large);
            var later = pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask();
            var laterId = _store.LastId;
            Assert.False(later.IsCompleted);

            await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, toldId);
            await FailureAsync(large, LatticeErrorEnum.Unavailable, largeId);
            await FailureAsync(later, LatticeErrorEnum.Unavailable, laterId);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        _store.ReturnStandby();
        await _store.DriveAsync(() => pieces.Get(1L) is not null, "The write in the store was not published.");
        Assert.Null(pieces.Get(2L));
        Assert.Null(pieces.Get(3L));
        Assert.Equal(2UL, (await pieces.InsertAsync(PieceSchema.Patterned(2, 100_000)).AsTask().WaitAsync(Bound)).Position.Sequence);
    }

    // No other write is under way: the window is one of the master's own transaction, and only the read holds the write up.
    [Fact]
    public async Task A_write_that_waits_for_a_read_to_release_memory_is_refused_while_the_read_goes_on()
    {
        await using var master = await _store.OpenAsync(fourSegments: true);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        using var read = await HeldRead.StartAsync(master, () => pieces.Get(1L)?.Id);

        // The index grows under the read, which holds the tables it retires.
        using var batch = master.CreateWriteBatch();
        for (var key = 2; key <= 200; key++)
        {
            batch.Insert(PieceSchema.Of(key, 4));
        }

        await batch.CommitAsync().AsTask().WaitAsync(Bound);
        Assert.True(master.Counters.RetiredIndexBytes >= UnitEstimate(1) + 1024, "The read holds too little for an insert to wait for.");

        using (LeaveAbout(master, 1024, out _))
        {
            var waits = RefusedWriteWait.Begins(master);
            var write = pieces.InsertAsync(PieceSchema.Of(300, 4)).AsTask();
            var id = _store.LastId;
            await RefusedWriteWait.ExpectWaitingAsync(waits, write);
            _store.LoseStandby();
            _store.Time.Advance(WriteCoordinator.GenerationDuration);
            _store.Time.DeliverDueTimers();

            await _store.DriveToFailureAsync(write, LatticeErrorEnum.Unavailable, id);
            Assert.False(read.HasLeft, "The read ended before the write was refused.");
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(1L, await read.ReleaseAsync());
        _store.ReturnStandby();
        Assert.Equal(3UL, (await _store.DriveToResultAsync(pieces.InsertAsync(PieceSchema.Of(300, 4)).AsTask())).Position.Sequence);
    }

    // One delete at a time may take the memory the master keeps for deletes; the one that was sent has it until it is settled.
    [Fact]
    public async Task A_delete_that_waits_for_the_memory_kept_for_deletes_is_refused_and_a_later_one_gets_it_once_the_first_is_settled()
    {
        await using var master = await _store.OpenAsync(fourSegments: true);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound);
        using var held = LeaveAbout(master, UnitEstimate(1) - 8, out _);
        _store.LoseStandby();
        var told = pieces.DeleteAsync(1L).AsTask();
        var toldId = _store.LastId;
        await _store.NotConfirmedAsync();
        var given = _store.WritesWithId;
        var waiting = pieces.DeleteAsync(2L).AsTask();
        Assert.Equal(given, _store.WritesWithId);

        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, toldId);
        await FailureAsync(waiting, LatticeErrorEnum.Unavailable, id: default);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        _store.ReturnStandby();
        var again = await _store.DriveToResultAsync(pieces.DeleteAsync(2L).AsTask());
        Assert.True(again.Changed);
        Assert.Equal(4UL, again.Position.Sequence);
        Assert.Null(pieces.Get(1L));
    }

    // A new write waits for the transaction with which the master begins a new minute of operation IDs. Nobody else waits, or
    // that transaction waits behind a write that was sent.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_that_waits_for_a_transaction_of_the_masters_own_is_refused_without_an_id_and_never_runs(bool behindASentWrite)
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby();
        var told = behindASentWrite ? pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask() : null;
        var toldId = behindASentWrite ? _store.LastId : default;
        if (behindASentWrite)
        {
            await _store.NotConfirmedAsync();
        }

        _store.Time.Advance(WriteCoordinator.GenerationDuration);
        var waiting = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        await _store.DriveToFailureAsync(waiting, LatticeErrorEnum.Unavailable, id: default);
        if (told is not null)
        {
            await FailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, toldId);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        _store.ReturnStandby();
        var next = await _store.DriveToResultAsync(pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask());
        Assert.Equal(behindASentWrite ? 2UL : 1UL, next.Position.Sequence);
        Assert.Null(pieces.Get(2L));
    }
}
