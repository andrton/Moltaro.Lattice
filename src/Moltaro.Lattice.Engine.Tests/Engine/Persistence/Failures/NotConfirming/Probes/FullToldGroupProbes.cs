using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes;

// A told group that holds every place of the master, with writes, deletes and repeats behind it on the master and through a
// child. Some callers leave, the admission timeout passes and the standby returns at the same instant, round after round.
public sealed class FullToldGroupProbes
{
    private const int Rounds = 16;
    private const int Waiting = 24;
    private const int Forwarded = 6;
    private const int Repeats = 6;

    private static readonly TimeSpan Admission = TimeSpan.FromSeconds(5);

    private readonly StoreWithStandby _store = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_place_is_free_again_and_every_answer_is_true_after_each_round(bool timesOut)
    {
        await using var master = await _store.OpenAsync(listens: true, admission: Admission);
        await using var child = await _store.OpenChildAsync(master);
        var pieces = master.Set<PieceSchema.Piece>();
        for (var key = 1; key <= CommitGroup.MaxOperations; key++)
        {
            await pieces.InsertAsync(PieceSchema.Of(key, 8)).AsTask().WaitAsync(Bound);
        }

        for (var round = 1; round <= Rounds; round++)
        {
            var reaches = round % 3 != 0;
            var told = await TellFullGroupAsync(master, round, reaches);
            using var leaves = new CancellationTokenSource();

            // New writes of keys of this round, every third with a caller that leaves, and deletes of what an earlier round left.
            var first = round * 1_000L;
            var writes = Enumerable.Range(0, Waiting + Forwarded).Select(place =>
                (Key: first + place, Write: (place < Waiting ? pieces : child.Set<PieceSchema.Piece>())
                    .InsertAsync(PieceSchema.Of(first + place, 4), place % 3 == 0 ? leaves.Token : default).AsTask())).ToArray();
            var delete = pieces.DeleteAsync(first - 1_000).AsTask();
            var repeats = told.Take(Repeats).Select((write, place) => pieces.ReplaceAsync(Counted(place + 1, round), write.Id, place % 2 == 0 ? leaves.Token : default).AsTask()).ToArray();
            await Task.WhenAll(OwnThread.Run(leaves.Cancel), OwnThread.Run(_store.ReturnStandby), OwnThread.Run(() =>
            {
                if (timesOut)
                {
                    _store.Time.Advance(Admission);
                    _store.Time.DeliverDueTimers();
                }
            }));

            var all = writes.Select(write => (Task)write.Write).Concat(repeats).Append(delete).ToArray();
            await _store.DriveAsync(Task.WhenAll(all.Select(each => each.ContinueWith(_ => { }, TaskScheduler.Default))));
            await _store.DriveAsync(() => master.Counters.QueuedWrites == 0, $"In round {round} {master.Counters.QueuedWrites} writes never left the master.");
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            foreach (var (key, write) in writes)
            {
                ExpectTrue(write, pieces.Get(key) is not null, $"insert {key} of round {round}");
            }

            foreach (var repeat in repeats)
            {
                Assert.True(!repeat.IsCompletedSuccessfully || reaches || (await repeat).Changed, $"A repeat of round {round} succeeded without a change.");
            }

            for (var place = 0; place < told.Length; place++)
            {
                // An absent write can run again only under a repeat of its ID.
                var ran = reaches || (place < Repeats && repeats[place].IsCompletedSuccessfully);
                Assert.True(ran == (pieces.Get(place + 1L)!.Count == round), $"Piece {place + 1} has the count {pieces.Get(place + 1L)!.Count} after round {round}.");
                Assert.InRange(_store.Sends(told[place].Id), 1, reaches || place >= Repeats ? 1 : 2);
            }
        }

        var last = await pieces.UpsertAsync(PieceSchema.Of(1, 5)).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(last.Position, Bound).AsTask().WaitAsync(Bound);
        Assert.Equal((ulong)_store.Provider.Journal.Count, last.Position.Sequence);
        Assert.Equal(Described(master), Described(child));
    }

    // Every piece is replaced while a status request holds the store, so that all go as one group; each caller is told.
    private async Task<(LatticeOperationId Id, Task Write)[]> TellFullGroupAsync(EngineDatabase master, int round, bool reaches)
    {
        using var held = new HeldEngineCallback();
        var looking = _store.Provider.LookingUp;
        _store.Provider.LookingUp = _ => held.HoldAsync();
        var status = master.GetOperationStatusAsync(_store.LastId).AsTask();
        await held.ReachedAsync(status);
        var writes = Enumerable.Range(1, CommitGroup.MaxOperations).Select(key =>
        {
            Task write = master.Set<PieceSchema.Piece>().ReplaceAsync(Counted(key, round)).AsTask();
            return (_store.LastId, write);
        }).ToArray();
        Assert.True(master.Counters.QueuedWrites == CommitGroup.MaxOperations,
            $"Before round {round} only {master.Counters.QueuedWrites} of {CommitGroup.MaxOperations} places were free.");
        _store.Provider.LookingUp = looking;
        _store.LoseStandby(reaches);
        held.Release();
        await status.WaitAsync(Bound);
        await _store.DriveAsync(Task.WhenAll(writes.Select(each => each.write)));
        foreach (var (id, write) in writes)
        {
            await DurableMaster.FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, id);
        }

        return writes;
    }

    // A caller that left, or was refused, has written nothing; one that has a result has.
    private static void ExpectTrue(Task write, bool isThere, string what)
    {
        var failure = write.Exception?.InnerException;
        Assert.True(write.IsCompletedSuccessfully == isThere, $"The {what} {(isThere ? "is" : "is not")} there and its caller was told: {failure?.ToString() ?? write.Status.ToString()}");
        Assert.True(failure is null or LatticeException { Error: LatticeErrorEnum.Unavailable } || failure is OperationCanceledException, $"The {what} ended with {failure}");
    }

    private static PieceSchema.Piece Counted(int key, int count)
    {
        var piece = PieceSchema.Of(key, 8);
        piece.Count = count;
        return piece;
    }

    private static string Described(EngineDatabase node) =>
        string.Join(" ", node.Set<PieceSchema.Piece>().Enumerate().OrderBy(piece => piece.Id).Select(piece => $"{piece.Id}:{piece.Count}:{piece.Name.Length}"));
}
