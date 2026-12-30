using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes;

// The standby comes back after an absence longer than IDs last, with a told group, a rotation, a retirement, a check, a
// status and repeats waiting for the store, and leaves once more at the call of the number given, for more than a window.
public sealed class LeavesAgainProbes
{
    private const int LastCall = 14;

    // More questions than the master asks in one window.
    private const int Questions = 14;

    private static readonly TimeSpan Interval = 1.5 * StoreWithStandby.Recovery;

    // What the check of the leadership, armed at the open, still has when the first window has ended.
    private static readonly TimeSpan LeftAfterAWindow = Interval - StoreWithStandby.Recovery;

    private readonly StoreWithStandby _store = new();
    private bool _counts;
    private bool _left;
    private bool _back;
    private int _calls;
    private int _asked;
    private int _arms;

    public static TheoryData<int, bool> Moments()
    {
        var moments = new TheoryData<int, bool>();
        for (var call = 1; call <= LastCall; call++)
        {
            moments.Add(call, false);
            moments.Add(call, true);
        }

        return moments;
    }

    [Theory]
    [MemberData(nameof(Moments))]
    public async Task Whichever_call_finds_the_standby_gone_again_the_told_group_is_settled_once_and_the_masters_own_work_is_made(int call, bool refusalsOnly)
    {
        LeaveAt(call);
        await using var master = await _store.OpenAsync(listens: true, interval: Interval);
        await using var child = await _store.OpenChildAsync(master);
        var pieces = master.Set<PieceSchema.Piece>();
        var original = await pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        await pieces.InsertAsync(PieceSchema.Of(5, 8)).AsTask().WaitAsync(Bound);
        var generation = child.Forwarder!.Generation;

        // The refusal of a duplicate key, and beside it a replace through the child.
        using var held = new HeldEngineCallback();
        _store.LoseStandbyAfterTheNextCommit(held);
        var before = pieces.InsertAsync(PieceSchema.Of(100, 8)).AsTask();
        await held.ReachedAsync(before);
        var refused = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var refusedId = _store.LastId;
        var replaced = refusalsOnly ? null : child.Set<PieceSchema.Piece>().ReplaceAsync(PieceSchema.Of(5, 4)).AsTask();
        var replacedId = _store.LastId;
        await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == (refusalsOnly ? 2 : 3), "The group did not come together.");
        held.Release();
        await before.WaitAsync(Bound);

        // The check of the leadership may already wait when the callers have been told.
        var waits = _store.TurnWaits;
        await _store.DriveToFailureAsync(refused, LatticeErrorEnum.IndeterminateOutcome, refusedId);
        if (replaced is not null)
        {
            await FailureAsync(replaced, LatticeErrorEnum.IndeterminateOutcome, replacedId);
        }

        _store.Time.Advance(new LatticeDatabaseOptions().OperationRetention + (3 * WriteCoordinator.GenerationDuration));
        _store.Time.DeliverDueTimers();
        await _store.Leadership.AdvanceOnceArmedAsync(LeftAfterAWindow, LeftAfterAWindow);
        var status = child.GetOperationStatusAsync(original.OperationId).AsTask();
        var repeat = pieces.InsertAsync(PieceSchema.Of(1, 4), refusedId).AsTask();
        await Eventually.HoldsAsync(() => _store.TurnWaits >= waits + 4, () => $"Of four, {_store.TurnWaits - waits} wait for the told group.");
        await _store.PassWindowsAsync(master, windows: 1);

        Volatile.Write(ref _counts, true);
        _store.ReturnStandby();
        await UntilTakenAsync(() => pieces.UpsertAsync(PieceSchema.Of(50, 4)).AsTask());
        await _store.DriveToFailureAsync(repeat, LatticeErrorEnum.DuplicateKey, refusedId);
        await UntilTakenAsync(() => master.RetireReceiptsAsync());
        await DriveOverWindowsAsync(status);
        Assert.Contains((await status).State, new[] { LatticeOperationStateEnum.Expired, LatticeOperationStateEnum.Unknown });

        // The next minute, whose generation the child learns.
        _store.Time.Advance(WriteCoordinator.GenerationDuration);
        _store.Time.DeliverDueTimers();
        await UntilTakenAsync(() => pieces.UpsertAsync(PieceSchema.Of(51, 4)).AsTask());
        var learned = Eventually.HoldsAsync(() => child.Forwarder.Generation > generation, "The child was not told of a new generation.");
        await DriveOverWindowsAsync(learned);
        await learned;
        await UntilTakenAsync(() => child.Set<PieceSchema.Piece>().UpsertAsync(PieceSchema.Of(52, 4)).AsTask());
        Volatile.Write(ref _counts, false);
        _store.ReturnStandby();
        await UntilTakenAsync(() => master.RetireReceiptsAsync());
        var last = await _store.DriveToResultAsync(pieces.UpsertAsync(PieceSchema.Of(53, 4)).AsTask());

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.False(_store.Provider.CameOutOfSequence, "A commit did not begin where the store ended.");
        Assert.Equal(1, _store.Sends(refusedId));
        Assert.Equal(1, _store.Sends(replacedId));
        Assert.Equal(_store.Provider.Journal.Count, _store.Provider.Journal.Select(entry => entry.OperationId).Distinct().Count());
        Assert.Equal((ulong)_store.Provider.Journal.Count, last.Position.Sequence);
        Assert.DoesNotContain(original.OperationId, _store.Provider.Receipts.Keys);
        await child.WaitForPositionAsync(last.Position, Bound).AsTask().WaitAsync(Bound);
        foreach (var node in new[] { master, child })
        {
            ExpectContent(node, refusalsOnly);
        }

        await child.CloseAsync().AsTask().WaitAsync(Bound);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await using var reopened = await _store.OpenAsync();
        ExpectContent(reopened, refusalsOnly);
        Assert.Equal(LatticeOperationStateEnum.Expired, (await reopened.GetOperationStatusAsync(refusedId).AsTask().WaitAsync(Bound)).State);
    }

    // A call that is refused at the end of a window, or told that its outcome is unknown, is made again.
    private async Task UntilTakenAsync(Func<Task> call)
    {
        for (var attempt = 0; ; attempt++)
        {
            var made = call();
            await DriveOverWindowsAsync(made);
            if (made.IsCompletedSuccessfully)
            {
                return;
            }

            var failure = await Assert.ThrowsAsync<LatticeException>(() => made);
            Assert.True(attempt < 4 && failure.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome,
                $"After {_calls} calls the store confirms, and attempt {attempt} ended so: {failure}");
        }
    }

    // The store is away for more than a window, and a call can wait behind work of the master's own, which has a window of its
    // own: the clock of the leadership moves until the task has ended, however it ends.
    private async Task DriveOverWindowsAsync(Task until)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            await Eventually.HoldsAsync(() => until.IsCompleted || _store.Leadership.ArmCount > _arms, () => $"After {_calls} calls the master armed no timer.");
            if (until.IsCompleted)
            {
                return;
            }

            Assert.True(waited.Elapsed < Bound, $"After {_calls} calls the master asks its store on and on, and a call has no answer.");
            _arms = _store.Leadership.ArmCount;
            _store.Leadership.Advance(StoreWithStandby.Step);
            _store.Leadership.DeliverDueTimers();
        }
    }

    private void LeaveAt(int call)
    {
        var provider = _store.Provider;
        var (confirming, looking, removing, committing) = (provider.Confirming!, provider.LookingUp!, provider.Removing!, provider.Committing!);
        provider.Confirming = token =>
        {
            if (!_left)
            {
                Count(disconnects: false);
            }
            else if (!_back && ++_asked > Questions)
            {
                _back = true;
                _store.ReturnStandby();
            }

            return confirming(token);
        };
        provider.LookingUp = token =>
        {
            Count(disconnects: true);
            return looking(token);
        };
        provider.Removing = (through, token) =>
        {
            Count(disconnects: true);
            return removing(through, token);
        };
        provider.Committing = token =>
        {
            Count(disconnects: false);
            return committing(token);
        };

        void Count(bool disconnects)
        {
            if (Volatile.Read(ref _counts) && !_left && ++_calls == call)
            {
                _left = true;
                _store.LoseStandby(reaches: call % 2 == 0);
                if (disconnects)
                {
                    _store.Disconnect();
                }
            }
        }
    }

    private static void ExpectContent(EngineDatabase node, bool refusalsOnly)
    {
        var pieces = node.Set<PieceSchema.Piece>();
        Assert.Equal(8, pieces.Get(1L)?.Name.Length);
        Assert.Equal(refusalsOnly ? 8 : 4, pieces.Get(5L)?.Name.Length);
        Assert.Equal(7, pieces.Enumerate().Count());
    }
}
