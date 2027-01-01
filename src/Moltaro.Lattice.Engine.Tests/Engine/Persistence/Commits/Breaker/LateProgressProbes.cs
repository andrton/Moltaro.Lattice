using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Commits.Breaker;

// A report of progress made after the task of its commit completed is ignored (ILatticePersistenceSession.CommitAsync,
// reportProgress): it is no progress of a later call, which ends PersistenceAttemptTimeout after it began when the
// store says nothing. The report comes from the first commit, which has completed; the later call is held in silence.
public sealed class LateProgressProbes
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_report_of_a_completed_commit_does_not_keep_a_silent_commit_alive()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: new ControlledTime());
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        var late = provider.CommitProgress!;

        var held = new SilentCall();
        provider.Committing = held.HoldAsync;
        var write = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();

        await ExpectEndAsync(held, late, time);
        provider.Committing = null;
        await Eventually.EndsAsync(write);
    }

    [Fact]
    public async Task A_report_of_a_completed_commit_does_not_keep_a_silent_read_of_a_receipt_alive()
    {
        var ids = new List<LatticeOperationId>();
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, ids.Add, attempt: Attempt, leadership: new ControlledTime());
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        var late = provider.CommitProgress!;

        var held = new SilentCall();
        provider.LookingUp = held.HoldAsync;
        var status = master.GetOperationStatusAsync(ids[0]).AsTask();

        await ExpectEndAsync(held, late, time);
        provider.LookingUp = null;
        await Eventually.EndsAsync(status);
    }

    // The late report comes at half of the attempt timeout; at its end the held call has been silent all along.
    private static async Task ExpectEndAsync(SilentCall held, Action late, ControlledTime time)
    {
        var token = await held.Began.WaitAsync(Bound);
        time.Advance(Attempt / 2);
        late();
        time.Advance(Attempt / 2);
        time.DeliverDueTimers();

        // Its timer either ends the call or waits for the rest the late report gave it.
        await Eventually.HoldsAsync(() => token.IsCancellationRequested || time.HasTimerDueIn(Attempt / 2), "The timer of the silent call did not fire.");
        var ended = token.IsCancellationRequested;

        // Whatever came of it, the call ends, so that the master can close.
        time.Advance(2 * Attempt);
        time.DeliverDueTimers();
        Assert.True(ended, "A report of a commit that had completed kept a later, silent call past PersistenceAttemptTimeout.");
    }

    // A call of the session that says nothing until its token ends it. A later one passes, as the commit of a group sent again.
    private sealed class SilentCall
    {
        private readonly TaskCompletionSource<CancellationToken> _began = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<CancellationToken> Began => _began.Task;

        public async Task HoldAsync(CancellationToken cancellationToken)
        {
            if (_began.TrySetResult(cancellationToken))
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).WaitAsync(Bound);
            }
        }
    }
}
