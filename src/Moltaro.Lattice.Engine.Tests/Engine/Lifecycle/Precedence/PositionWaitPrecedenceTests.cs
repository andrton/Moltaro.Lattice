using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Replication.Forwarding.ForwardPayload;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;

// The precedence of the outcomes of a wait for a position (WaitForPositionAsync), when two of its conditions
// hold at its decision.
// - At the call: cancelled (OperationCanceledException) over Closed (ObjectDisposedException) over Faulted or
//   not Ready (Unavailable) over a position of another history (HistoryMismatch) over a position reached
//   over the loss of the master (SynchronizationTimeout).
// - Registered: Closed, then Faulted (Unavailable) over cancelled over reached within the budget over the
//   loss of the master over the timeout (SynchronizationTimeout).
// The conditions are made before the call, or, for a registered wait, held where they meet: the token's
// own callback waits behind one of the test (HeldCancellation), so that the token is cancelled while the
// wait has not been told, and the loss of the master then wakes the wait.
public sealed class PositionWaitPrecedenceTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);

    [Theory(Skip = InstanceLifecycle.NotBuilt)]
    [InlineData(LatticeDatabaseStateEnum.Created)]
    [InlineData(LatticeDatabaseStateEnum.Faulted)]
    [InlineData(LatticeDatabaseStateEnum.Closed)]
    public async Task A_wait_with_a_cancelled_token_reports_its_token_before_the_state_of_the_instance(LatticeDatabaseStateEnum state)
    {
        await using var master = await MasterInAsync(state);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var waiting = master.WaitForPositionAsync(PositionOf(1, 1), Deadline, cancellation.Token).AsTask();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
    }

    [Theory]
    [InlineData(LatticeDatabaseStateEnum.Created)]
    [InlineData(LatticeDatabaseStateEnum.Faulted)]
    public async Task A_wait_on_a_closed_instance_reports_ObjectDisposedException_whether_it_had_faulted_or_never_opened(LatticeDatabaseStateEnum before)
    {
        await using var master = await MasterInAsync(before);
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        var waiting = master.WaitForPositionAsync(PositionOf(1, 1), Deadline).AsTask();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(Bound));
    }

    [Fact]
    public async Task A_wait_for_a_position_of_another_history_reports_Unavailable_on_a_faulted_instance()
    {
        await using var master = await PieceSchema.OpenAsync();
        var history = HistoryOf(master.Position);
        var foreign = PositionOf(history == 1 ? 2UL : 1UL, 1);
        await MasterFault.FaultAsync(master, id: 1);

        var waiting = master.WaitForPositionAsync(foreign, Deadline).AsTask();

        var refused = await Assert.ThrowsAsync<LatticeException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    // A read with a session waits for its position through the same wait of the position clock, so this
    // pair holds for it as well (SessionReadPrecedenceTests).
    [Fact]
    public async Task A_wait_for_a_position_of_another_history_reports_HistoryMismatch_on_a_child_that_lost_its_master()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var foreign = PositionOf(HistoryOf(child.Position) == 1 ? 2UL : 1UL, 1);

        // The close of a master waits for its child to end the connection, which the child does only
        // once it has marked itself without a master.
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        var waiting = child.WaitForPositionAsync(foreign, Deadline).AsTask();

        var refused = await Assert.ThrowsAsync<LatticeException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.HistoryMismatch, refused.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
    }

    [Fact]
    public async Task A_registered_wait_whose_token_is_cancelled_reports_its_token_when_the_child_then_loses_its_master()
    {
        var timerArmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new PositionWaitTime(afterFirstTimer: timerArmed.SetResult);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { PositionWaitTime = time });
        var unreached = PositionOf(HistoryOf(child.Position), PositionSequence.Of(child.Position) + 1);
        using var cancellation = new CancellationTokenSource();

        var waiting = child.WaitForPositionAsync(unreached, Deadline, cancellation.Token).AsTask();
        await timerArmed.Task.WaitAsync(Bound);
        using var notification = new HeldCancellation(cancellation.Token);
        var cancelling = cancellation.CancelAsync();

        try
        {
            await notification.ReachedAsync();
            Assert.False(waiting.IsCompleted);

            await master.CloseAsync().AsTask().WaitAsync(Bound);

            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
            Assert.Equal(cancellation.Token, cancelled.CancellationToken);
            Assert.False(cancelling.IsCompleted);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        }
        finally
        {
            notification.Release();
            await cancelling.WaitAsync(Bound);
        }
    }

    // A master of PieceSchema in the state given: made and not opened (Created), opened and faulted, or
    // opened and closed.
    private static async Task<EngineDatabase> MasterInAsync(LatticeDatabaseStateEnum state)
    {
        if (state == LatticeDatabaseStateEnum.Created)
        {
            return (EngineDatabase)LatticeDatabase.Create(new LatticeDatabaseOptions
            {
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                Schema = PieceSchema.Schema,
            });
        }

        var master = await PieceSchema.OpenAsync();

        if (state == LatticeDatabaseStateEnum.Faulted)
        {
            await MasterFault.FaultAsync(master, id: 1);
        }
        else
        {
            await master.CloseAsync().AsTask().WaitAsync(Bound);
        }

        Assert.Equal(state, master.State);

        return master;
    }
}
