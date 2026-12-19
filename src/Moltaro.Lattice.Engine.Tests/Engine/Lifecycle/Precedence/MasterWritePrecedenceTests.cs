using Moltaro.Lattice.Engine.Tests.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;

// The precedence of the outcomes of a write of a master, by its stage.
// - At the call, and a batch whose parts the close let go of: a token cancelled at the call
//   (OperationCanceledException) over Closed (ObjectDisposedException) and over Faulted.
// - Inside the barrier of the close, before it is dispatched: Faulted (Unavailable) over a token cancelled
//   after the write entered the barrier.
// An admitted write is held before its dispatch behind a write of its entity whose commit the persistence
// step holds (HeldPersistence). The token's own callback waits behind one of the test (HeldCancellation),
// so that the token is cancelled while the write has not been told, and the fault then ends the write.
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

    [Fact]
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
}
