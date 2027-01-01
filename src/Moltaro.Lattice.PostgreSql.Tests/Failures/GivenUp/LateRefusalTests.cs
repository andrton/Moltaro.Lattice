using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// A healthy server refuses a small write, and the refusal comes after the master has given the write up. The driver does not
// hear it (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends"), so only a lookup settles the write.
public sealed class LateRefusalTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(2);

    // Somebody holds the receipts for longer than an attempt and shorter than the recovery, as VACUUM FULL does.
    [PostgreSqlFact]
    public async Task A_small_write_whose_refusal_comes_after_its_attempt_is_sent_again_once_its_receipt_can_be_looked_up_and_ends_with_Unavailable()
    {
        const string Store = "late_refusal";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var attempts = new AttemptProvider(new LatticePostgreSqlProvider(proxy.ConnectionString, Store));
        await using var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, Store, attempt: Attempt, provider: attempts));
        await using var gate = await StoreGate.OpenAsync(database.ConnectionString);
        var refusal = await StoreRefusal.OfAsync(database.ConnectionString, Store, "commit");
        var items = master.Set("Item");
        var asking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        attempts.BeforeQuestions = asking.Task;

        proxy.HoldRepliesFrom(refusal.Message);
        var write = items.InsertAsync(Item(items, 1, 1)).AsTask();
        await attempts.CommitEnded.WaitAsync(TestWait.Bound);
        Assert.Equal(1, proxy.HeldReplies);
        await gate.HoldAsync($"{Store}.receipts");
        proxy.ReleaseReplies();
        asking.SetResult();

        // The next lookup waits in a process of its own, since one that was given up takes its connection with it.
        var first = await gate.UntilHeldAsync(write);
        await Eventually.HoldsAsync(async _ => await gate.UntilHeldAsync(write) != first, "The lookup that waits for the receipts was not given up.");
        Assert.Equal(1, attempts.Commits);
        await gate.ReleaseAsync();

        // The refusal of the second send is heard.
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(await Eventually.EndsAsync(write)).Error);
        Assert.Equal(2, attempts.Commits);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        await refusal.LiftAsync();
        Assert.True((await items.InsertAsync(Item(items, 1, 2)).AsTask().WaitAsync(TestWait.Bound)).Changed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }
}
