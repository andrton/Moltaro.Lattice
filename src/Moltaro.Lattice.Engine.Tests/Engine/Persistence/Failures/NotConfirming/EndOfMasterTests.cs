using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// What ends a master whose store did not confirm: a window in which the store did not say so again, another master, and a
// close. Whoever still waits then gets the answer he gets without a standby in question.
public sealed class EndOfMasterTests
{
    // The window in which the store changes had its answer, and ends before the first one without.
    private static readonly TimeSpan TwoWindows = 2 * (StoreWithStandby.Recovery + StoreWithStandby.Step);

    private readonly StoreWithStandby _store = new();

    [Fact]
    public async Task A_window_in_which_the_store_did_not_answer_ends_the_master_also_after_windows_in_which_it_did()
    {
        await using (var master = await _store.OpenAsync())
        {
            var writes = await WriteAsync(master, told: true);
            _store.BecomeUnreachable();

            Assert.InRange(await DriveToFaultAsync(master), StoreWithStandby.Step, TwoWindows);
            await ExpectEndedAsync(writes);
        }

        await ExpectCommittedAfterAReopenAsync();
    }

    [Fact]
    public async Task A_store_that_confirms_again_but_does_not_tell_whether_the_write_is_in_it_ends_the_master()
    {
        await using (var master = await _store.OpenAsync())
        {
            var writes = await WriteAsync(master, told: true);
            _store.Provider.LookingUp = _ => Task.FromException(new LatticeException(LatticeErrorEnum.Unavailable, "The lookup failed."));
            _store.ReturnStandby();

            Assert.InRange(await DriveToFaultAsync(master), StoreWithStandby.Step, TwoWindows);
            await ExpectEndedAsync(writes);
        }

        _store.Provider.LookingUp = null;
        await ExpectCommittedAfterAReopenAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_master_ends_this_one_at_once_before_and_after_the_telling(bool told)
    {
        await using var master = await _store.OpenAsync();
        var writes = await WriteAsync(master, told);
        _store.LoseToAnotherMaster();

        Assert.InRange(await DriveToFaultAsync(master), TimeSpan.Zero, 2 * StoreWithStandby.Step);
        await ExpectEndedAsync(writes);
    }

    // No clock moves during the close.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_close_ends_at_once_before_and_after_the_telling(bool told)
    {
        await using (var master = await _store.OpenAsync())
        {
            var writes = await WriteAsync(master, told);
            await master.CloseAsync().AsTask().WaitAsync(Bound);
            await ExpectEndedAsync(writes);
        }

        await ExpectCommittedAfterAReopenAsync();
    }

    // The standby goes away. Piece 1 is sent, and its caller told and one more window past when the test asks for it; then a
    // repeat of it and piece 2 wait.
    private async Task<Writes> WriteAsync(EngineDatabase master, bool told)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby();
        var sent = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var sentId = _store.LastId;
        await _store.NotConfirmedAsync();
        if (told)
        {
            await _store.DriveToFailureAsync(sent, LatticeErrorEnum.IndeterminateOutcome, sentId);
            await _store.PassWindowsAsync(master, windows: 1);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        var repeat = pieces.InsertAsync(PieceSchema.Of(1, 4), sentId).AsTask();
        var waiting = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        return new Writes(sent, sentId, repeat, waiting, _store.LastId);
    }

    private async Task<TimeSpan> DriveToFaultAsync(EngineDatabase master)
    {
        var moved = await _store.DriveAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The master stayed Ready.");
        Assert.Equal(LatticeStatusReasonEnum.Faulted, master.GetLocalStatus().Reason);
        return moved;
    }

    private async Task ExpectEndedAsync(Writes writes)
    {
        await FailureAsync(writes.Sent, LatticeErrorEnum.IndeterminateOutcome, writes.SentId);
        await FailureAsync(writes.Repeat, LatticeErrorEnum.IndeterminateOutcome, writes.SentId);
        await FailureAsync(writes.Waiting, LatticeErrorEnum.Unavailable, writes.WaitingId);
        Assert.Equal(1, _store.Sends(writes.SentId));
    }

    private async Task ExpectCommittedAfterAReopenAsync()
    {
        _store.ReturnStandby();
        await using var reopened = await _store.OpenAsync();
        Assert.Equal(4, reopened.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        Assert.Null(reopened.Set<PieceSchema.Piece>().Get(2L));
    }

    private sealed record Writes(Task Sent, LatticeOperationId SentId, Task Repeat, Task Waiting, LatticeOperationId WaitingId);
}
