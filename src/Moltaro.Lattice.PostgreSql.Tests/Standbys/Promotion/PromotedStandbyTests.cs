using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Promotion;

// What a synchronous standby is for: the first server is lost, and what the application was told about each of its writes is
// true on the standby that takes its place.
public sealed class PromotedStandbyTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    [PostgreSqlFact]
    public async Task Every_write_told_as_a_success_is_on_the_promoted_standby_none_told_as_unavailable_is_and_the_master_goes_on()
    {
        const string Store = "lost_server";
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        var calls = new EndedCallsProvider(new LatticePostgreSqlProvider(pair.ConnectionString(primary: false), Store));
        var writes = new ConcurrentQueue<(int Product, Task<LatticeWriteResult> Write)>();

        LatticeDatabaseStateEnum state;

        // The master waits for its store for longer than the whole outage takes.
        await using (var master = await LatticeDatabase.OpenAsync(Options("", Store, recovery: 2 * TestWait.Bound, provider: calls)))
        {
            using var stop = new CancellationTokenSource();
            var writing = WriteAsync(master.Set("Item"), writes, stop.Token);
            await WrittenAsync(writes, 5);
            await writes.First().Write;

            // Three calls that the standby did not confirm have come to their end.
            await pair.StopReceivingAsync();
            var ended = calls.Ended;
            await Eventually.HoldsAsync(() => calls.Ended >= ended + 3, "The calls to the store did not end while the standby was away.");
            await pair.First.KillAsync();
            await pair.PromoteAsync();

            // The writes begun from now on meet a store that is there.
            await WrittenAsync(writes, writes.Count + 5);
            await stop.CancelAsync();
            await writing;
            await Task.WhenAll(writes.Select(async write => await Record.ExceptionAsync(() => write.Write))).WaitAsync(2 * TestWait.Bound);
            state = master.State;
        }

        await using var reopened = await LatticeDatabase.OpenAsync(Options(pair.Second.ConnectionString, Store));
        var untrue = new List<string>();
        foreach (var (product, write) in writes)
        {
            var error = write.Exception?.InnerException as LatticeException;

            // A write refused before it was given an ID never ran.
            var id = error is null ? (await write).OperationId : error.OperationId;
            var stored = reopened.Set("Item").Get(Key(product)) is not null;
            var status = id is { } known ? (await reopened.GetOperationStatusAsync(known)).State : LatticeOperationStateEnum.Unknown;
            var line = $"{product}: told {error?.Error.ToString() ?? "a success"}, {(stored ? "stored" : "not stored")}, status {status}";
            output.WriteLine(line);
            if (stored != (status == LatticeOperationStateEnum.Committed) || (error is null && !stored) ||
                (error?.Error == LatticeErrorEnum.Unavailable && stored))
            {
                untrue.Add(line);
            }
        }

        Assert.Empty(untrue);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, state);
        Assert.True(writes.Last().Write.IsCompletedSuccessfully, "The master did not go on after the promotion: its last write failed.");
    }

    // One write after another at a slow pace, whether or not those before have ended.
    private static async Task WriteAsync(ILatticeSet items, ConcurrentQueue<(int, Task<LatticeWriteResult>)> writes, CancellationToken stop)
    {
        for (var product = 1; !stop.IsCancellationRequested; product++)
        {
            writes.Enqueue((product, items.InsertAsync(Item(items, product, product)).AsTask()));
            await Task.Delay(Pause, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static Task WrittenAsync(ConcurrentQueue<(int, Task<LatticeWriteResult>)> writes, int count) =>
        Eventually.HoldsAsync(() => writes.Count >= count, "The application did not go on writing.");
}
