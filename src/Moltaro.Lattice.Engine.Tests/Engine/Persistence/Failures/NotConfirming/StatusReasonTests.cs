using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// How somebody learns why nothing is confirmed: the reason of the status of the Ready master, from the first answer of the
// store that it does not confirm to its first confirmation, and the failure of the store inside what a caller gets.
public sealed class StatusReasonTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly StoreWithStandby _store = new();

    [Fact]
    public async Task A_master_that_is_written_to_reports_the_reason_from_the_first_answer_until_the_standby_is_back()
    {
        await using var master = await _store.OpenAsync();
        Assert.Equal(LatticeStatusReasonEnum.None, master.GetLocalStatus().Reason);
        _store.LoseStandby();
        var told = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _store.LastId;
        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, id);
        ExpectNotConfirming(master);
        await _store.PassWindowsAsync(master, windows: 1);
        ExpectNotConfirming(master);

        _store.ReturnStandby();
        await _store.DriveToResultAsync(master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        Assert.Equal(LatticeStatusReasonEnum.None, master.GetLocalStatus().Reason);

        // Again, and before any window has ended.
        _store.LoseStandby();
        var next = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 4)).AsTask();
        await ReportedAsync(master, LatticeStatusReasonEnum.StoreNotConfirming);
        Assert.False(next.IsCompleted);
        _store.ReturnStandby();
        await _store.DriveToResultAsync(next);
        Assert.Equal(LatticeStatusReasonEnum.None, master.GetLocalStatus().Reason);
    }

    // It commits by itself once a minute, whatever the interval of the check of its leadership.
    [Fact]
    public async Task A_master_that_nobody_writes_to_notices_by_its_own_commit_stays_Ready_and_goes_on_by_itself()
    {
        await using var master = await _store.OpenAsync();
        _store.LoseStandby();
        await CommitOfItsOwnAsync(() => _store.Answers > 0);

        // A write of the test ends with the window of that commit.
        await _store.PassWindowsAsync(master, windows: 1);
        ExpectNotConfirming(master);
        Assert.Empty(_store.Provider.Commits);

        _store.ReturnStandby();
        await CommitOfItsOwnAsync(() => master.GetLocalStatus().Reason == LatticeStatusReasonEnum.None);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(1UL, (await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound)).Position.Sequence);
    }

    [Fact]
    public async Task The_check_of_the_leadership_asks_once_at_each_interval_and_leaves_the_store_free_in_between()
    {
        await using var master = await _store.OpenAsync(interval: Interval);
        var stored = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        _store.Disconnect();

        // Well beyond the storage recovery wait.
        for (var check = 1; check <= 5; check++)
        {
            await _store.Leadership.AdvanceOnceArmedAsync(Interval, Interval);
            await _store.NotConfirmedAsync(answers: check - 1);
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(stored.OperationId).AsTask().WaitAsync(Bound)).State);
            Assert.Equal(check, _store.Answers);
            ExpectNotConfirming(master);
        }

        _store.ReturnStandby();
        await _store.Leadership.AdvanceOnceArmedAsync(Interval, Interval);
        await ReportedAsync(master, LatticeStatusReasonEnum.None);
        Assert.Equal(LatticeOperationStateEnum.Committed, (await master.GetOperationStatusAsync(stored.OperationId).AsTask().WaitAsync(Bound)).State);
    }

    // The store answers only when the window ends, so its answer is the last failure of the store.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_caller_gets_at_the_end_of_a_window_names_the_last_failure_of_the_store(bool sent)
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby(reaches: true, waits: true);
        if (!sent)
        {
            _store.Disconnect();
        }

        var first = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var firstId = _store.LastId;
        await Eventually.HoldsAsync(() => _store.Provider.Confirmations > 0, "The master did not try to take its store back.");
        var waiting = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        var waitingId = _store.LastId;

        await _store.Leadership.AdvanceOnceArmedAsync(StoreWithStandby.Recovery, StoreWithStandby.Recovery);
        var error = sent ? LatticeErrorEnum.IndeterminateOutcome : LatticeErrorEnum.Unavailable;
        _store.ExpectNamed(await FailureAsync(first, error, firstId));
        _store.ExpectNamed(await FailureAsync(waiting, LatticeErrorEnum.Unavailable, waitingId));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [Fact]
    public async Task What_a_caller_gets_when_a_store_that_cannot_be_reached_ends_the_master_names_the_last_failure_of_the_store_too()
    {
        await using var master = await _store.OpenAsync();
        _store.BecomeUnreachable();
        var write = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();

        var failure = await _store.DriveToFailureAsync(write, LatticeErrorEnum.Unavailable, _store.LastId);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        _store.ExpectNamed(failure);
    }

    private static void ExpectNotConfirming(EngineDatabase master)
    {
        var status = master.GetLocalStatus();
        Assert.Equal(LatticeDatabaseStateEnum.Ready, status.State);
        Assert.Equal(LatticeStatusReasonEnum.StoreNotConfirming, status.Reason);
    }

    private static Task ReportedAsync(EngineDatabase master, LatticeStatusReasonEnum reason) =>
        Eventually.HoldsAsync(() => master.GetLocalStatus().Reason == reason,
            () => $"The master reports the reason {master.GetLocalStatus().Reason}, not {reason}.");

    // Lets the master commit a transaction of its own, until the condition holds.
    private async Task CommitOfItsOwnAsync(Func<bool> until)
    {
        await WatchingAsync(_store.Time);
        _store.Time.Advance(WriteCoordinator.GenerationDuration);
        await Eventually.HoldsAsync(() =>
        {
            _store.Time.DeliverDueTimers();
            return until();
        }, "The master did not commit by itself.");
    }
}
