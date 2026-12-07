using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Replication.Forwarding.ForwardPayload;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;

// The precedence of the outcomes of a write of a master, by its stage.
// - At the call, and a batch whose parts the close let go of: a token cancelled at the call
//   (OperationCanceledException) over Closed (ObjectDisposedException) and over Faulted.
// - Inside the barrier of the close, before it is dispatched: Faulted (Unavailable) over a token cancelled
//   after the write entered the barrier over a session of another history (HistoryMismatch); the wait for
//   the position of its session ranks as a wait for a position does (PositionWaitPrecedenceTests).
// An admitted write is held before its dispatch behind a write of its entity whose commit the persistence
// step holds (HeldPersistence); a write waits for the position of its session when the session names the
// next position of the master, which the wait registers with its timer (PositionWaitTime). The token's own
// callback waits behind one of the test (HeldCancellation), so that the token is cancelled while the write
// has not been told, and the fault or the close then ends the write.
public sealed class MasterWritePrecedenceTests
{
    [Fact]
    public async Task A_write_with_a_cancelled_token_reports_its_token_on_a_closed_master()
    {
        await using var master = await PieceSchema.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var writing = pieces.InsertAsync(PieceSchema.Of(1, name: 8), cancellation.Token).AsTask();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
    }

    [Fact(Skip = InstanceLifecycle.NotBuilt)]
    public async Task A_batch_committed_with_a_cancelled_token_after_the_close_reports_its_token()
    {
        await using var master = await PieceSchema.OpenAsync();
        var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(1, name: 8));
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var committing = batch.CommitAsync(cancellation.Token).AsTask();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => committing.WaitAsync(Bound));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
    }

    [Fact]
    public async Task A_write_with_a_cancelled_token_reports_its_token_on_a_faulted_master()
    {
        await using var master = await PieceSchema.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        await MasterFault.FaultAsync(master, id: 1);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var writing = pieces.InsertAsync(PieceSchema.Of(2, name: 8), cancellation.Token).AsTask();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
    }

    [Fact(Skip = InstanceLifecycle.NotBuilt)]
    public async Task A_write_with_a_session_of_another_history_reports_Unavailable_on_a_faulted_master()
    {
        await using var master = await PieceSchema.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var foreign = new LatticeSession(PositionOf(HistoryOf(master.Position) == 1 ? 2UL : 1UL, 1));
        await MasterFault.FaultAsync(master, id: 1);

        var writing = pieces.InsertAsync(PieceSchema.Of(2, name: 8), foreign).AsTask();

        var refused = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    [Fact]
    public async Task A_write_with_a_cancelled_token_and_a_session_of_another_history_reports_its_token()
    {
        await using var master = await PieceSchema.OpenAsync();
        var foreign = new LatticeSession(PositionOf(HistoryOf(master.Position) == 1 ? 2UL : 1UL, 1));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var writing = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8), foreign, cancellation.Token).AsTask();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
    }

    [Fact]
    public async Task An_admitted_write_whose_token_is_cancelled_reports_Unavailable_when_the_master_faults_before_its_dispatch()
    {
        var storage = new HeldPersistence(holding: false);
        await using var master = await EngineMaster.OpenAsync(PieceSchema.Schema, new EngineTestInputs { Persistence = storage });
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, name: 8));
        using var cancellation = new CancellationTokenSource();
        HeldCancellation? notification = null;
        Task? cancelling = null;

        try
        {
            storage.Hold();
            var first = pieces.ReplaceAsync(PieceSchema.Of(1, name: 9)).AsTask();
            var commit = await storage.NextAsync();
            var second = pieces.ReplaceAsync(PieceSchema.Of(1, name: 10), cancellation.Token).AsTask();
            Assert.False(second.IsCompleted);
            Assert.Equal(2, master.Counters.QueuedWrites);

            notification = new HeldCancellation(cancellation.Token);
            cancelling = cancellation.CancelAsync();
            await notification.ReachedAsync();

            master.ArmFault(EngineFaultPointEnum.BeforePublication);
            commit.Release();

            var refused = await Assert.ThrowsAsync<LatticeException>(() => second.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.False(cancelling.IsCompleted);
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, (await Assert.ThrowsAsync<LatticeException>(() => first.WaitAsync(Bound))).Error);
        }
        finally
        {
            notification?.Dispose();
            storage.ReleaseAll();

            if (cancelling is not null)
            {
                await cancelling.WaitAsync(Bound);
            }
        }
    }

    [Fact]
    public async Task A_write_waiting_for_its_session_whose_token_is_cancelled_reports_Unavailable_when_the_master_closes()
    {
        var timerArmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new PositionWaitTime(afterFirstTimer: timerArmed.SetResult);
        await using var master = await EngineMaster.OpenAsync(PieceSchema.Schema, new EngineTestInputs { PositionWaitTime = time });
        var unreached = PositionOf(HistoryOf(master.Position), PositionSequence.Of(master.Position) + 1);
        using var cancellation = new CancellationTokenSource();

        var writing = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8), new LatticeSession(unreached), cancellation.Token).AsTask();
        await timerArmed.Task.WaitAsync(Bound);
        using var notification = new HeldCancellation(cancellation.Token);
        var cancelling = cancellation.CancelAsync();

        try
        {
            await notification.ReachedAsync();
            Assert.False(writing.IsCompleted);

            var closing = master.CloseAsync().AsTask();

            var refused = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.False(cancelling.IsCompleted);
            await closing.WaitAsync(Bound);
        }
        finally
        {
            notification.Release();
            await cancelling.WaitAsync(Bound);
        }
    }
}
