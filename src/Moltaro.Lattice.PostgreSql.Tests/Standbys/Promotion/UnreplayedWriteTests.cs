using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Promotion;

// A standby confirms a commit once it has received it, and shows it only once it has replayed it. Between the two the store
// there looks as if the write had never been sent.
public sealed class UnreplayedWriteTests
{
    [PostgreSqlFact]
    public async Task A_write_that_the_standby_received_and_does_not_show_yet_is_never_told_as_unavailable_and_is_there_after_the_promotion()
    {
        const string Store = "unreplayed";
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await using var proxy = new NetworkProxy(pair.First.ConnectionString);
        var calls = new EndedCallsProvider(new LatticePostgreSqlProvider(pair.ConnectionString(primary: false, proxy), Store));
        var ids = new List<LatticeOperationId>();
        await using (var master = await LatticeDatabase.OpenAsync(Options("", Store, recovery: TestWait.Bound, capture: ids.Add, provider: calls)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            await pair.UntilShownAsync($"{Store}.receipts", 1);
            await pair.HoldReplayAsync();
            proxy.DropReplies();
            var write = items.InsertAsync(Item(items, 2, 2)).AsTask();
            await Eventually.HoldsAsync(async _ => await ReceiptsAsync(pair.First) == 2, "The write did not commit on the first server.");
            Assert.Equal(1, await ReceiptsAsync(pair.Second));

            var ended = calls.Ended;
            await pair.First.KillAsync();

            // Its commit and two questions for the leadership: the master has met the standby.
            await Eventually.HoldsAsync(() => write.IsCompleted || calls.Ended >= ended + 3, "The master did not ask for its store.");
            await pair.PromoteAsync();

            var told = await Record.ExceptionAsync(() => write.WaitAsync(TestWait.Bound));
            Assert.True(told is null or LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome }, $"The write, which is stored, was told {told}");
        }

        await using var reopened = await LatticeDatabase.OpenAsync(Options(pair.Second.ConnectionString, Store));
        Assert.Equal(LatticeOperationStateEnum.Committed, (await reopened.GetOperationStatusAsync(ids[1])).State);
        Assert.Equal(2, reopened.Set("Item").Get(Key(2))!.Get<int>("Quantity"));
    }

    private static Task<long> ReceiptsAsync(PostgreSqlContainer server) => server.AskAsync<long>("SELECT count(*) FROM unreplayed.receipts");
}
