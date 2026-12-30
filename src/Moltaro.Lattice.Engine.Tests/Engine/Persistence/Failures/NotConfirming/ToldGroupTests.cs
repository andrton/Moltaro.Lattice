using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A group whose callers were told IndeterminateOutcome is settled once the store confirms again: published once and in its
// place when it is in the store, given back when it is not, and never sent again.
public sealed class ToldGroupTests
{
    private readonly StoreWithStandby _store = new();

    [Fact]
    public async Task Writes_that_are_in_the_store_are_published_once_and_before_every_later_write_of_their_entities_on_a_child_too()
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var pieces = master.Set<PieceSchema.Piece>();
        for (var key = 1L; key <= 3; key++)
        {
            await pieces.InsertAsync(PieceSchema.Of(key, 8)).AsTask().WaitAsync(Bound);
        }

        using var held = new HeldEngineCallback();
        _store.LoseStandbyAfterTheNextCommit(held);
        var before = pieces.InsertAsync(PieceSchema.Of(100, 8)).AsTask();
        await held.ReachedAsync(before);
        var replaced = pieces.ReplaceAsync(PieceSchema.Of(1, 4)).AsTask();
        var replacedId = _store.LastId;
        var deleted = pieces.DeleteAsync(2L).AsTask();
        var deletedId = _store.LastId;
        using var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(4, 4));
        batch.Delete("Piece", 3L);
        var batched = batch.CommitAsync().AsTask();
        var batchedId = _store.LastId;
        held.Release();
        Assert.Equal(4UL, (await before.WaitAsync(Bound)).Position.Sequence);
        await child.WaitForPositionAsync((await before).Position, Bound).AsTask().WaitAsync(Bound);

        await _store.DriveToFailureAsync(replaced, LatticeErrorEnum.IndeterminateOutcome, replacedId);
        await FailureAsync(deleted, LatticeErrorEnum.IndeterminateOutcome, deletedId);
        await FailureAsync(batched, LatticeErrorEnum.IndeterminateOutcome, batchedId);
        Assert.Equal([8, 8, 8, null], Names(master));
        Assert.Equal([8, 8, 8, null], Names(child));
        Assert.Equal(4UL, master.Position.Sequence);

        var later = pieces.ReplaceAsync(PieceSchema.Of(1, 6)).AsTask();
        var laterId = _store.LastId;
        _store.ReturnStandby();
        var last = await _store.DriveToResultAsync(later);
        Assert.Equal(8UL, last.Position.Sequence);
        await child.WaitForPositionAsync(last.Position, Bound).AsTask().WaitAsync(Bound);
        Assert.Equal([6, null, null, 4], Names(master));
        Assert.Equal([6, null, null, 4], Names(child));
        Assert.Equal(last.Position, master.Position);
        Assert.Equal(last.Position, child.Position);

        LatticeOperationId[] sent = [replacedId, deletedId, batchedId, laterId];
        for (var place = 0; place < sent.Length; place++)
        {
            var status = await master.GetOperationStatusAsync(sent[place]).AsTask().WaitAsync(Bound);
            Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
            Assert.Equal(5UL + (ulong)place, status.Result?.Position.Sequence);
            Assert.Equal(1, _store.Sends(sent[place]));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_write_is_not_sent_again_after_its_caller_was_told_however_many_windows_pass(bool reaches)
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby(reaches);
        var told = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _store.LastId;
        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, id);

        await _store.PassWindowsAsync(master, windows: 3);
        Assert.Equal(1, _store.Sends(id));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Null(pieces.Get(1L));

        // The caller repeated its write as a new one meanwhile.
        _store.ReturnStandby();
        var next = await _store.DriveToResultAsync(pieces.UpsertAsync(PieceSchema.Of(1, 5)).AsTask());
        Assert.Equal(reaches ? 2UL : 1UL, next.Position.Sequence);
        Assert.Equal(5, pieces.Get(1L)?.Name.Length);
        Assert.Equal(1, _store.Sends(id));
        Assert.Equal(reaches ? 2 : 1, _store.Provider.Journal.Count);
    }

    // An ID that has its outcome is refused once LatticeDatabaseOptions.OperationRetention has passed; one without it is not.
    [Fact]
    public async Task A_write_that_is_in_the_store_is_published_and_answers_its_repeat_also_when_the_standby_was_away_longer_than_outcomes_are_kept()
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby();
        var told = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _store.LastId;
        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, id);

        _store.Time.Advance(2 * new LatticeDatabaseOptions().OperationRetention);
        _store.Time.DeliverDueTimers();
        await _store.PassWindowsAsync(master, windows: 1);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        var repeat = pieces.InsertAsync(PieceSchema.Of(1, 4), id).AsTask();

        _store.ReturnStandby();
        Assert.Equal(1UL, (await _store.DriveToResultAsync(repeat)).Position.Sequence);
        Assert.Equal(4, pieces.Get(1L)?.Name.Length);
        Assert.Equal(1, _store.Sends(id));
    }

    [Fact]
    public async Task A_write_that_is_not_in_the_store_gives_back_its_memory_its_unique_value_and_its_place()
    {
        await using var master = await _store.OpenAsync(UniqueSchema.Schema);
        var accounts = master.Set<UniqueSchema.Account>();
        await accounts.InsertAsync(UniqueSchema.Of(1, "ann", data: 1_000)).AsTask().WaitAsync(Bound);
        await accounts.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        master.DrainRetired();
        var charged = master.Budget.Charged;

        _store.LoseStandby(reaches: false);
        var told = accounts.InsertAsync(UniqueSchema.Of(1, "ann", data: 1_000)).AsTask();
        var id = _store.LastId;
        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, id);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        // A repeat ends once the group is given back.
        var repeat = accounts.InsertAsync(UniqueSchema.Of(1, "ann", data: 1_000), id).AsTask();
        _store.ReturnStandby();
        await _store.DriveToFailureAsync(repeat, LatticeErrorEnum.Unavailable, id);
        master.DrainRetired();
        Assert.Equal(charged, master.Budget.Charged);
        Assert.Equal(0, master.Counters.QueuedWrites);
        Assert.Empty(UniqueSchema.OwnersOf(accounts, "ann"));
        Assert.Equal(2UL, master.Position.Sequence);

        // Each takes a place of its own while the first commit is held.
        using var held = new HeldEngineCallback();
        _store.Provider.Committing = _ => held.HoldAsync();
        var writes = Enumerable.Range(2, CommitGroup.MaxOperations)
            .Select(key => accounts.InsertAsync(UniqueSchema.Of(key, key == 2 ? "ann" : $"other {key}")).AsTask()).ToArray();
        Assert.Equal(CommitGroup.MaxOperations, master.Counters.QueuedWrites);
        held.Release();
        await Task.WhenAll(writes).WaitAsync(Bound);
        Assert.Equal([2L], UniqueSchema.OwnersOf(accounts, "ann"));
    }

    // One group holds every place the master has for writes.
    [Fact]
    public async Task Writes_that_are_in_the_store_give_back_their_memory_and_their_places_once_when_they_are_published()
    {
        const int Count = CommitGroup.MaxOperations;
        await using var master = await _store.OpenAsync();
        for (var key = 1; key <= Count; key++)
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(key, 8)).AsTask().WaitAsync(Bound);
        }

        // Replaces of the same size: what the structures need for one such group they have after the first.
        await Task.WhenAll(await ReplaceTogetherAsync(master, count: 1)).WaitAsync(Bound);
        master.DrainRetired();
        var charged = master.Budget.Charged;

        var told = await ReplaceTogetherAsync(master, count: 2, sending: () => _store.LoseStandby());
        var id = _store.LastId;
        await _store.DriveAsync(Task.WhenAll(told));
        foreach (var write in told)
        {
            var failure = await Assert.ThrowsAsync<LatticeException>(() => write);
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
        }

        Assert.Equal(Count, master.Counters.QueuedWrites);
        Assert.Equal(Count, _store.Provider.Commits.Single(ids => ids.Contains(id)).Length);

        _store.ReturnStandby();
        await _store.DriveAsync(() => master.Counters.QueuedWrites == 0, "The told writes did not leave the master.");
        Assert.Equal(3UL * Count, master.Position.Sequence);
        Assert.All(Enumerable.Range(1, Count), key => Assert.Equal(2, master.Set<PieceSchema.Piece>().Get((long)key)?.Count));

        await Task.WhenAll(await ReplaceTogetherAsync(master, count: 3)).WaitAsync(Bound);
        master.DrainRetired();
        Assert.Equal(charged, master.Budget.Charged);
        Assert.Equal(1, _store.Sends(id));
    }

    // Replaces every piece while a status request holds the store, so that all of them go to the store as one group.
    private async Task<Task<LatticeWriteResult>[]> ReplaceTogetherAsync(EngineDatabase master, int count, Action? sending = null)
    {
        using var held = new HeldEngineCallback();
        var looking = _store.Provider.LookingUp;
        _store.Provider.LookingUp = _ => held.HoldAsync();
        var status = master.GetOperationStatusAsync(_store.LastId).AsTask();
        await held.ReachedAsync(status);
        var writes = Enumerable.Range(1, CommitGroup.MaxOperations).Select(key =>
        {
            var piece = PieceSchema.Of(key, 8);
            piece.Count = count;
            return master.Set<PieceSchema.Piece>().ReplaceAsync(piece).AsTask();
        }).ToArray();
        Assert.Equal(CommitGroup.MaxOperations, master.Counters.QueuedWrites);

        _store.Provider.LookingUp = looking;
        sending?.Invoke();
        held.Release();
        await status.WaitAsync(Bound);
        return writes;
    }

    // The store keeps the refusal of a write by its own condition as the outcome of its ID.
    [Fact]
    public async Task A_refusal_the_store_did_not_confirm_is_told_as_uncertain_and_answers_the_repeat_once_the_standby_is_back()
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var stored = await pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        var told = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _store.LastId;
        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, id);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        var waiting = pieces.InsertAsync(PieceSchema.Of(1, 4), id).AsTask();
        _store.ReturnStandby();
        await _store.DriveToFailureAsync(waiting, LatticeErrorEnum.DuplicateKey, id);
        await FailureAsync(pieces.InsertAsync(PieceSchema.Of(1, 4), id).AsTask(), LatticeErrorEnum.DuplicateKey, id);
        Assert.Equal(1, _store.Sends(id));
        Assert.Equal(LatticeOperationStateEnum.Rejected, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
        Assert.Equal(stored.Position, master.Position);
        Assert.Equal(8, pieces.Get(1L)?.Name.Length);
    }

    // The length of the name of the pieces 1 to 4, null for one the node does not hold.
    private static int?[] Names(EngineDatabase node) =>
        [.. Enumerable.Range(1, 4).Select(key => node.Set<PieceSchema.Piece>().Get((long)key)?.Name.Length)];
}
