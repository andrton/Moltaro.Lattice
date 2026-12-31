using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// A healthy server refuses a small write, and the refusal reaches the master after it has given the write up. Somebody holds
// the receipts for longer than an attempt, as VACUUM FULL does, so that no lookup can settle the write.
public sealed class LateRefusalTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(2);

    [PostgreSqlTheory]
    [InlineData("before_lookup", false)]
    [InlineData("during_lookup", true)]
    public async Task A_small_write_whose_refusal_comes_after_its_attempt_ends_with_Unavailable_and_the_master_stays_Ready(string store, bool duringLookup)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var attempts = new AttemptProvider(new LatticePostgreSqlProvider(proxy.ConnectionString, store));
        await using var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, store, attempt: Attempt, provider: attempts));
        await using var gate = await StoreGate.OpenAsync(database.ConnectionString);
        var refusal = await StoreRefusal.OfAsync(database.ConnectionString, store, "commit");
        var items = master.Set("Item");
        var leading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        attempts.BeforeQuestions = leading.Task;

        // The driver waits for the answer to its cancel request, and its call returns no earlier.
        proxy.HoldRepliesFrom(refusal.Message);
        proxy.HoldNext();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = refusal.WhenReadAsync(read.SetResult, () => items.InsertAsync(Item(items, 1, 1)).AsTask());
        await Eventually.HoldsAsync(() => write.IsCompleted || proxy is { HeldReplies: 1, HeldBytes: > 0 }, "The refused write was not given up.");
        await gate.HoldAsync($"{store}.receipts");
        if (duringLookup)
        {
            // The process that refused the write keeps the store as long as the session does not know of the refusal.
            Assert.True(await database.EndLeadershipAsync(store));
            leading.SetResult();
            await gate.UntilHeldAsync(write);
        }

        proxy.ReleaseReplies();
        await read.Task.WaitAsync(TestWait.Bound);
        await proxy.ReleaseNextAsync();
        await attempts.CommitEnded.WaitAsync(TestWait.Bound);
        leading.TrySetResult();

        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(await Eventually.EndsAsync(write)).Error);
        Assert.Equal(1, attempts.Commits);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        await gate.ReleaseAsync();
        await refusal.LiftAsync();
        Assert.True((await items.InsertAsync(Item(items, 1, 2)).AsTask().WaitAsync(TestWait.Bound)).Changed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }
}
