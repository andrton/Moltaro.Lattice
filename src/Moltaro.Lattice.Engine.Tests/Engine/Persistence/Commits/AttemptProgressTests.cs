using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Commits;

// An attempt ends once PersistenceAttemptTimeout passes on the operation clock without progress, however long it has
// run in all (ILatticePersistenceSession.CommitAsync, reportProgress). The store is a hook that takes the commit while
// the test reports progress for it, and then takes nothing more until the attempt's token ends it.
public sealed class AttemptProgressTests
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(10);

    // Shorter than an attempt: the time between two reports of progress while the store takes the commit.
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task An_attempt_that_makes_progress_for_three_attempt_timeouts_ends_just_after_PersistenceAttemptTimeout_from_its_last_progress_and_not_before()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: new ControlledTime());
        var pieces = master.Set<PieceSchema.Piece>();

        var attempt = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Committing = async token =>
        {
            // The group is sent again once this attempt has ended.
            provider.Committing = null;
            attempt.SetResult(token);
            await Task.Delay(Timeout.Infinite, token).WaitAsync(Bound);
        };
        var write = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var token = await attempt.Task.WaitAsync(Bound);

        for (var moved = Step; moved <= 3 * Attempt; moved += Step)
        {
            provider.CommitProgress!();
            time.Advance(Step);
            time.DeliverDueTimers();
            Assert.False(token.IsCancellationRequested, $"The attempt ended {moved.TotalSeconds} s into a commit that the store kept taking.");
        }

        provider.CommitProgress!();
        time.Advance(Attempt - Tick);
        time.DeliverDueTimers();
        Assert.False(token.IsCancellationRequested, "The attempt ended before PersistenceAttemptTimeout from its last progress.");

        // A notification with less than a millisecond left arms again for a millisecond (PeerDeadline.TimerDelay).
        time.Advance(TimeSpan.FromMilliseconds(1));
        time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => token.IsCancellationRequested,
            "The attempt did not end within a millisecond after PersistenceAttemptTimeout from its last progress.");

        // What the write reports once its attempt has ended is not this test's claim.
        await Eventually.EndsAsync(write);
    }
}
