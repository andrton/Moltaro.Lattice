using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A repeat of a write whose group is not settled joins it and is not refused when a window ends: it gets the outcome the
// store has once it confirms again, or ends by its own LatticeDatabaseOptions.OperationAdmissionTimeout.
public sealed class RepeatTests
{
    private readonly StoreWithStandby _store = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_waits_over_the_end_of_a_window_and_gets_the_outcome_of_a_write_that_is_in_the_store(bool throughAChild)
    {
        await using var nodes = await OpenAsync(throughAChild);
        var (id, repeats) = await RepeatOverWindowsAsync(nodes, reaches: true);

        _store.ReturnStandby();
        foreach (var repeat in repeats)
        {
            var result = await _store.DriveToResultAsync(repeat);
            Assert.Equal(1UL, result.Position.Sequence);
            Assert.True(result.Changed);
            Assert.Equal(id, result.OperationId);
        }

        Assert.Equal(4, nodes.Node.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        Assert.Equal(1UL, nodes.Master.Position.Sequence);
        Assert.Equal(1, _store.Sends(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_waits_over_the_end_of_a_window_and_is_refused_when_the_write_is_not_in_the_store_and_the_same_ID_then_runs(bool throughAChild)
    {
        await using var nodes = await OpenAsync(throughAChild);
        var (id, repeats) = await RepeatOverWindowsAsync(nodes, reaches: false);

        _store.ReturnStandby();
        foreach (var repeat in repeats)
        {
            await _store.DriveToFailureAsync(repeat, LatticeErrorEnum.Unavailable, id);
        }

        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(0UL, nodes.Master.Position.Sequence);
        Assert.Equal(1, _store.Sends(id));

        var again = await _store.DriveToResultAsync(Repeat(nodes.Node, id));
        Assert.Equal(id, again.OperationId);
        Assert.Equal(1UL, again.Position.Sequence);
        Assert.Equal(4, nodes.Node.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_whose_own_admission_timeout_passes_first_is_told_that_the_outcome_is_unknown_and_the_write_is_settled_all_the_same(bool throughAChild)
    {
        var admission = TimeSpan.FromSeconds(5);
        await using var nodes = await OpenAsync(throughAChild, admission);
        var (id, repeats) = await RepeatOverWindowsAsync(nodes, reaches: true);

        _store.Time.Advance(admission);
        _store.Time.DeliverDueTimers();
        foreach (var repeat in repeats)
        {
            await FailureAsync(repeat, LatticeErrorEnum.IndeterminateOutcome, id);
        }

        _store.ReturnStandby();
        var again = await _store.DriveToResultAsync(Repeat(nodes.Node, id));
        Assert.Equal(1UL, again.Position.Sequence);
        Assert.Equal(1, _store.Sends(id));
    }

    // The earlier call ended long ago, so only the store knows its outcome.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_whose_receipt_the_master_could_not_read_is_told_that_the_earlier_call_may_have_run_and_to_send_the_same_ID_again(bool throughAChild)
    {
        await using var nodes = await OpenAsync(throughAChild);
        var original = await nodes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        _store.Disconnect();

        var refused = await _store.DriveToFailureAsync(Repeat(nodes.Node, original.OperationId), LatticeErrorEnum.Unavailable, original.OperationId);
        Assert.Contains("earlier call may have run", refused.Message, StringComparison.Ordinal);
        Assert.Contains("same ID", refused.Message, StringComparison.Ordinal);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, nodes.Master.State);
        if (!throughAChild)
        {
            _store.ExpectNamed(refused);
        }

        _store.ReturnStandby();
        var again = await _store.DriveToResultAsync(Repeat(nodes.Node, original.OperationId));
        Assert.Equal(original.Position, again.Position);
        Assert.Single(_store.Provider.Journal);
    }

    // The child that sent the write is the one that repeats it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_that_was_told_repeats_its_own_write_and_gets_the_outcome_of_the_store(bool reaches)
    {
        await using var nodes = await OpenAsync(throughAChild: true);
        _store.LoseStandby(reaches);
        var id = await _store.TellAsync(nodes.Master, nodes.Node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask());
        var repeat = Repeat(nodes.Node, id);
        await _store.PassWindowsAsync(nodes.Node, windows: 2);
        Assert.False(repeat.IsCompleted, "The repeat ended with a window.");

        _store.ReturnStandby();
        if (!reaches)
        {
            await _store.DriveToFailureAsync(repeat, LatticeErrorEnum.Unavailable, id);
            Assert.Equal(0UL, nodes.Master.Position.Sequence);
            repeat = Repeat(nodes.Node, id);
        }

        var result = await _store.DriveToResultAsync(repeat);
        Assert.Equal(id, result.OperationId);
        Assert.Equal(1UL, result.Position.Sequence);
        Assert.Equal(4, nodes.Node.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        Assert.Equal(reaches ? 1 : 2, _store.Sends(id));
    }

    [Fact]
    public async Task A_repeat_of_an_older_ID_that_waits_behind_a_told_write_is_told_that_the_earlier_call_may_have_run()
    {
        await using var master = await _store.OpenAsync();
        var original = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        await _store.TellAsync(master, master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask());

        var refused = await _store.DriveToFailureAsync(Repeat(master, original.OperationId), LatticeErrorEnum.Unavailable, original.OperationId);
        Assert.Contains("earlier call may have run", refused.Message, StringComparison.Ordinal);
        Assert.Contains("same ID", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing", refused.Message, StringComparison.OrdinalIgnoreCase);
        _store.ExpectAnswerNamed(refused);

        _store.ReturnStandby();
        Assert.Equal(original.Position, (await _store.DriveToResultAsync(Repeat(master, original.OperationId))).Position);
        Assert.Equal(2UL, master.Position.Sequence);
    }

    // Within one window the store does not confirm, confirms, and cannot be reached before it is given what was waiting: the
    // window still ends as one in which it did not confirm.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_call_is_told_what_became_of_it_although_the_store_confirmed_for_a_moment_before_the_window_ended(bool repeats)
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var original = await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        var confirmed = 0;
        _store.Provider.LookingUp = LoseOnceConfirmed(_store.Provider.LookingUp!);
        _store.Provider.Committing = LoseOnceConfirmed(_store.Provider.Committing!);
        _store.LoseStandby();
        _store.Disconnect();
        var call = repeats ? Repeat(master, original.OperationId) : pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        var id = repeats ? original.OperationId : _store.LastId;
        await _store.NotConfirmedAsync();

        _store.ReturnStandby();
        var refused = await _store.DriveToFailureAsync(call, LatticeErrorEnum.Unavailable, id);
        Assert.Equal(1, confirmed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Contains(repeats ? "earlier call may have run" : "Nothing of this call was applied", refused.Message, StringComparison.Ordinal);
        _store.ExpectAnswerNamed(refused);

        Func<CancellationToken, Task> LoseOnceConfirmed(Func<CancellationToken, Task> ordinary) => token =>
        {
            if (_store.Answers > 0 && Interlocked.Exchange(ref confirmed, 1) == 0)
            {
                _store.BecomeUnreachable();
            }

            return ordinary(token);
        };
    }

    // The connection had ended before the write was sent, so nothing of it can be in the store.
    [Fact]
    public async Task A_repeat_that_joined_a_write_of_which_nothing_was_sent_is_refused_with_it_and_the_same_ID_then_runs()
    {
        await using var master = await _store.OpenAsync();
        _store.LoseStandby();
        _store.Disconnect();
        var write = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _store.LastId;
        await _store.NotConfirmedAsync();
        var repeat = Repeat(master, id);

        await _store.DriveToFailureAsync(write, LatticeErrorEnum.Unavailable, id);
        await FailureAsync(repeat, LatticeErrorEnum.Unavailable, id);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Empty(_store.Provider.Receipts);

        _store.ReturnStandby();
        var again = await _store.DriveToResultAsync(Repeat(master, id));
        Assert.Equal(id, again.OperationId);
        Assert.Equal(1UL, again.Position.Sequence);
        Assert.Single(_store.Provider.Journal);
    }

    // It waits as a repeat does, and is judged once the store says what became of the first request.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_different_request_under_the_ID_of_a_told_write_conflicts_with_it_when_it_is_in_the_store_and_runs_when_it_is_not(bool reaches)
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby(reaches);
        var id = await _store.TellAsync(master, pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask());
        var different = pieces.InsertAsync(PieceSchema.Of(2, 5), id).AsTask();
        await _store.PassWindowsAsync(master, windows: 2);
        Assert.False(different.IsCompleted, "The different request ended with a window.");

        _store.ReturnStandby();
        if (reaches)
        {
            await _store.DriveToFailureAsync(different, LatticeErrorEnum.OperationConflict, id);
        }
        else
        {
            Assert.Equal(id, (await _store.DriveToResultAsync(different)).OperationId);
        }

        Assert.Equal(1UL, master.Position.Sequence);
        Assert.Equal(reaches ? 4 : null, pieces.Get(1L)?.Name.Length);
        Assert.Equal(reaches ? null : 5, pieces.Get(2L)?.Name.Length);
    }

    // Sends the insert of piece 1, repeats it before and after its caller was told, and lets two more windows end: the
    // repeats still wait then.
    private async Task<(LatticeOperationId Id, Task<LatticeWriteResult>[] Repeats)> RepeatOverWindowsAsync(Nodes nodes, bool reaches)
    {
        _store.LoseStandby(reaches);
        var told = nodes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _store.LastId;
        await _store.NotConfirmedAsync();
        var early = Repeat(nodes.Node, id);
        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, id);
        var late = Repeat(nodes.Node, id);

        await _store.PassWindowsAsync(nodes.Node, windows: 2);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, nodes.Master.State);
        Assert.False(early.IsCompleted, "The repeat made before the telling ended with a window.");
        Assert.False(late.IsCompleted, "The repeat made after the telling ended with a window.");
        return (id, [early, late]);
    }

    private static Task<LatticeWriteResult> Repeat(EngineDatabase node, LatticeOperationId id) =>
        node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4), id).AsTask();

    private async Task<Nodes> OpenAsync(bool throughAChild, TimeSpan? admission = null)
    {
        var master = await _store.OpenAsync(listens: throughAChild, admission: admission);
        try
        {
            return new Nodes(master, throughAChild ? await _store.OpenChildAsync(master) : null);
        }
        catch
        {
            await master.DisposeAsync().AsTask().WaitAsync(Bound);
            throw;
        }
    }

    // A master, its child when a test has one, and the one of the two that repeats.
    private sealed class Nodes(EngineDatabase master, EngineDatabase? child) : IAsyncDisposable
    {
        public EngineDatabase Master => master;

        public EngineDatabase Node => child ?? master;

        public async ValueTask DisposeAsync()
        {
            if (child is not null)
            {
                await child.DisposeAsync().AsTask().WaitAsync(Bound);
            }

            await master.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }
}
