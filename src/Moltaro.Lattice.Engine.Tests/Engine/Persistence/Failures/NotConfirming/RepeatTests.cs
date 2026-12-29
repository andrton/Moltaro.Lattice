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
        var original = await nodes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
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
            await master.DisposeAsync();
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
                await child.DisposeAsync();
            }

            await master.DisposeAsync();
        }
    }
}
