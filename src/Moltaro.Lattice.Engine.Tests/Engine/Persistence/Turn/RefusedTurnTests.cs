using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Turn;

// What follows a write refused because the turn of the store was not had in time: the write behind it in the order of
// their entity takes its place and waits for the turn with a bound of its own.
public sealed class RefusedTurnTests
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Recovery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task A_write_behind_a_write_refused_for_the_turn_waits_in_its_place_and_commits_once_the_holder_leaves()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        var waits = 0;
        await using var master = await OpenAsync(provider, time, attempt: Attempt, leadership: leadership, recovery: Recovery,
            interval: Interval, waitingForTurn: () => Interlocked.Increment(ref waits));
        var pieces = master.Set<PieceSchema.Piece>();

        // The holder: a check of the leadership whose confirmation makes no progress.
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Confirming = async _ =>
        {
            begun.TrySetResult();
            await release.Task.WaitAsync(Bound);
            return true;
        };
        await Eventually.HoldsAsync(() => leadership.ArmedTimers > 0, "The check of the leadership did not wait for its interval.");
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await begun.Task.WaitAsync(Bound);

        try
        {
            var first = pieces.UpsertAsync(PieceSchema.Of(1, 4)).AsTask();
            var second = pieces.UpsertAsync(PieceSchema.Of(1, 5)).AsTask();
            await Eventually.HoldsAsync(() => Volatile.Read(ref waits) == 1, "The first write did not wait for the turn.");

            time.Advance(Recovery + Attempt + Attempt);
            time.DeliverDueTimers();
            var refused = await Assert.ThrowsAsync<LatticeException>(() => first.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            await Eventually.HoldsAsync(() => Volatile.Read(ref waits) == 2, "The second write did not wait for the turn in its place.");
            Assert.False(second.IsCompleted);

            release.TrySetResult();
            Assert.True((await second.WaitAsync(Bound)).Changed);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Single(provider.Journal);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }
}
