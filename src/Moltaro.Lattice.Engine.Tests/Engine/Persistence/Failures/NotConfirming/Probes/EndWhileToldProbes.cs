using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes;

// A close, or a fault of the publication, while a group is told or being settled, with everything waiting that can wait:
// each caller gets one answer, and the store alone says after a reopen what became of the group.
public sealed class EndWhileToldProbes
{
    private const string Team = "team";
    private const int Races = 25;

    private readonly StoreWithStandby _store = new();

    // The question waits in the server, the master pauses between two questions, or the answer of the lookup is under way.
    // No clock moves during the close.
    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task A_close_ends_every_wait_beside_a_told_group_and_the_store_decides_after_a_reopen(int moment, bool reaches)
    {
        LatticeOperationId id;
        await using (var master = await _store.OpenAsync(listens: true))
        await using (var child = await _store.OpenChildAsync(master))
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(9, 8)).AsTask().WaitAsync(Bound);
            var handle = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
            _store.LoseStandby(reaches);
            id = await _store.TellAsync(master, master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask());

            var release = handle.DisposeAsync().AsTask();
            var next = child.Locks.AcquireSharedAsync(Team, ReplicationNodes.BeyondTheBound).AsTask();
            var repeat = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4), id).AsTask();
            var waiting = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask();
            var forwarded = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 4)).AsTask();
            var status = master.GetOperationStatusAsync(id).AsTask();
            await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == 3, () => $"{master.Counters.QueuedWrites} writes wait at the master, not 3.");

            using var held = new HeldEngineCallback();
            if (moment == 0)
            {
                _store.LoseStandby(reaches, waits: true);
                var asked = _store.Provider.Confirmations;
                await _store.DriveAsync(() => _store.Provider.Confirmations > asked, "The master asked its store no more.");
            }
            else if (moment == 2)
            {
                var looking = _store.Provider.LookingUp!;
                _store.Provider.LookingUp = async token =>
                {
                    await held.HoldAsync();
                    await looking(token);
                };
                _store.ReturnStandby();
                await _store.DriveAsync(held.ReachedAsync());
            }

            var close = master.CloseAsync().AsTask();
            held.Release();
            await close.WaitAsync(Bound);
            ExpectEnded(await RefusedOrAsync(repeat), LatticeErrorEnum.IndeterminateOutcome, mayPass: moment == 2);
            ExpectEnded(await RefusedOrAsync(waiting), LatticeErrorEnum.Unavailable, mayPass: moment == 2);
            await Record.ExceptionAsync(() => forwarded.WaitAsync(Bound));
            await Record.ExceptionAsync(() => next.WaitAsync(Bound));
            await Record.ExceptionAsync(() => status.WaitAsync(Bound));
            await release.WaitAsync(Bound);
        }

        await ExpectOnceAfterAReopenAsync(id, reaches);
    }

    // The first write of the group, that of the master, is published or not, and the one of the child behind it never is.
    // Nobody who repeats them waits for ever.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_fault_in_the_publication_of_a_told_group_answers_each_repeat_once_and_loses_nothing(int published)
    {
        foreach (var point in Enum.GetValues<EngineFaultPointEnum>())
        {
            var store = new StoreWithStandby();
            LatticeOperationId ofChild;
            LatticeOperationId ofMaster;
            await using (var master = await store.OpenAsync(listens: true))
            await using (var child = await store.OpenChildAsync(master))
            {
                var handle = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
                using var held = new HeldEngineCallback();
                store.LoseStandbyAfterTheNextCommit(held);
                var before = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(9, 8)).AsTask();
                await held.ReachedAsync(before);
                var one = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
                ofChild = store.LastId;
                await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == 2, "The write of the child did not reach the master.");
                var two = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask();
                ofMaster = store.LastId;
                held.Release();
                await before.WaitAsync(Bound);
                await store.DriveToFailureAsync(one, LatticeErrorEnum.IndeterminateOutcome, ofChild);
                await store.DriveToFailureAsync(two, LatticeErrorEnum.IndeterminateOutcome, ofMaster);

                // The write of the child was looked up first, while the other one was prepared at once.
                Assert.Equal([ofMaster, ofChild], store.Provider.Commits[^1]);

                var release = handle.DisposeAsync().AsTask();
                var next = master.Locks.AcquireExclusiveAsync(Team, ReplicationNodes.BeyondTheBound).AsTask();
                Task<LatticeWriteResult>[] repeats =
                [
                    master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4), ofMaster).AsTask(),
                    master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4), ofChild).AsTask(),
                ];
                master.ArmFault(point, published);
                store.ReturnStandby();
                await store.DriveAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The fault did not end the master.");
                for (var place = 0; place < repeats.Length; place++)
                {
                    var answer = await RefusedOrAsync(repeats[place]);
                    LatticeErrorEnum? expected = place < published ? null : LatticeErrorEnum.IndeterminateOutcome;
                    Assert.True(answer?.Error == expected, $"At {point} the repeat of write {place} of the group ended so: {answer?.ToString() ?? "with a result"}");
                }

                await Assert.ThrowsAsync<LatticeException>(() => next.WaitAsync(Bound));
                await master.CloseAsync().AsTask().WaitAsync(Bound);
                await release.WaitAsync(Bound);
            }

            await using var reopened = await store.OpenAsync();
            Assert.Equal([1L, 2L, 9L], reopened.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order());
            Assert.Equal(3, store.Provider.Journal.Count);
            Assert.Equal(1, store.Sends(ofChild));
            Assert.Equal(1, store.Sends(ofMaster));
            Assert.Equal(LatticeOperationStateEnum.Committed, (await reopened.GetOperationStatusAsync(ofChild).AsTask().WaitAsync(Bound)).State);
        }
    }

    // The window ends, the standby returns and the master closes at the same instant.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_close_at_the_instant_of_the_telling_or_of_the_settling_leaves_one_answer_and_one_write(bool settling)
    {
        for (var race = 0; race < Races; race++)
        {
            var store = new StoreWithStandby();
            var reaches = race % 2 == 0;
            await using (var master = await store.OpenAsync())
            {
                store.LoseStandby(reaches);
                var write = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
                var id = store.LastId;
                var waiting = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask();
                if (settling)
                {
                    await store.DriveToFailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, id);
                }
                else
                {
                    await store.NotConfirmedAsync();
                }

                var repeat = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4), id).AsTask();
                using var start = new Barrier(3);
                var clock = OwnThread.Run(() =>
                {
                    start.SignalAndWait(Bound);
                    store.Leadership.Advance(StoreWithStandby.Recovery);
                    store.Leadership.DeliverDueTimers();
                });
                var standby = OwnThread.Run(() =>
                {
                    start.SignalAndWait(Bound);
                    store.ReturnStandby();
                });
                start.SignalAndWait(Bound);
                await master.CloseAsync().AsTask().WaitAsync(Bound);
                await Task.WhenAll(clock, standby).WaitAsync(Bound);

                // Without the telling the write can still have its result.
                ExpectEnded(await RefusedOrAsync(write), LatticeErrorEnum.IndeterminateOutcome, mayPass: !settling);
                var waited = await RefusedOrAsync(waiting);
                Assert.True(waited is null || waited.Error == LatticeErrorEnum.Unavailable || store.Sends(waited.OperationId!.Value) > 0, $"The waiting write ended so: {waited}");
                await Record.ExceptionAsync(() => repeat.WaitAsync(Bound));
                Assert.InRange(store.Sends(id), 1, settling ? 1 : 2);
                if (repeat.IsCompletedSuccessfully || write.IsCompletedSuccessfully)
                {
                    Assert.Contains(id, store.Provider.Receipts.Keys);
                }

                if (waited?.Error == LatticeErrorEnum.Unavailable)
                {
                    Assert.DoesNotContain(waited.OperationId!.Value, store.Provider.Receipts.Keys);
                }
            }

            store.ReturnStandby();
            await using var reopened = await store.OpenAsync();
            Assert.Equal(store.Provider.Journal.Count, reopened.Set<PieceSchema.Piece>().Enumerate().Count());
            Assert.Equal(store.Provider.Journal.Count, store.Provider.Journal.Select(entry => entry.OperationId).Distinct().Count());
        }
    }

    private static void ExpectEnded(LatticeException? failure, LatticeErrorEnum error, bool mayPass)
    {
        if (failure is null)
        {
            Assert.True(mayPass, $"A write succeeded that should have ended with {error}.");
        }
        else
        {
            Assert.True(failure.Error == error || (mayPass && failure.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome), $"Not {error}: {failure}");
        }
    }

    // What the write was refused with, null for a result.
    private static async Task<LatticeException?> RefusedOrAsync(Task write)
    {
        try
        {
            await write.WaitAsync(Bound);
            return null;
        }
        catch (LatticeException failure)
        {
            return failure;
        }
    }

    private async Task ExpectOnceAfterAReopenAsync(LatticeOperationId id, bool reaches)
    {
        _store.ReturnStandby();
        await using var reopened = await _store.OpenAsync();
        Assert.Equal(1, _store.Sends(id));
        Assert.Equal(reaches ? 4 : null, reopened.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        Assert.Equal(_store.Provider.Journal.Count, reopened.Set<PieceSchema.Piece>().Enumerate().Count());
        Assert.Equal(reaches ? LatticeOperationStateEnum.Committed : LatticeOperationStateEnum.Unknown, (await reopened.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
        await using var free = await reopened.Locks.TryAcquireExclusiveAsync(Team);
        Assert.NotNull(free);
        Assert.True((await reopened.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(4, 4)).AsTask().WaitAsync(Bound)).Changed);
    }
}
