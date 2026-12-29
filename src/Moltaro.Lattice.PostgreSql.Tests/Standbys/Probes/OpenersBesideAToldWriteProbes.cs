using Moltaro.Lattice.Access;
using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// Other instances try to open the store of a master that has told a write, while the server confirms nothing: many that give up
// soon, one whose client vanished while its server process waits with the lock, and one that waits until the server confirms.
public sealed class OpenersBesideAToldWriteProbes
{
    private const string Store = "openers";
    private const int Impatient = 3;
    private const int Windows = 4;

    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(1);

    private readonly List<LatticeOperationId> _ids = [];

    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_master_serves_beside_every_open_that_is_not_confirmed_and_its_told_write_is_there_once(bool vanished, bool stays)
    {
        await using var server = await PostgreSqlContainer.StartAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(server.ConnectionString, Store,
            recovery: TimeSpan.FromSeconds(4), interval: Attempt, capture: _ids.Add, attempt: Attempt));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        var number = await NumberAsync(server);
        await server.RequireStandbyAsync("nobody");
        await ExpectAsync(LatticeErrorEnum.IndeterminateOutcome, items.InsertAsync(Item(items, 2, 2)).AsTask());
        var id = _ids[^1];
        var repeat = items.InsertAsync(Item(items, 2, 2), id).AsTask();

        if (vanished)
        {
            var opening = await WaitingOpenAsync(server, proxy.ConnectionString, TimeSpan.FromSeconds(3));
            proxy.StallLast();
            await ExpectAsync(LatticeErrorEnum.Unavailable, opening);
            Assert.True(await OpensWaitAsync(server), "The process of the open that vanished did not stay.");
        }

        using var stop = new CancellationTokenSource();
        var refused = 0;
        var impatient = Enumerable.Range(0, Impatient).Select(async place =>
        {
            for (var tried = 0; !stop.IsCancellationRequested; tried++)
            {
                await ExpectAsync(LatticeErrorEnum.Unavailable, OpenAsync(server.ConnectionString, TimeSpan.FromMilliseconds(200 + (((tried * 7) + place) % 10 * 90))));
                Interlocked.Increment(ref refused);
                await Task.Delay(50, CancellationToken.None);
            }
        }).ToArray();
        for (var window = 0; window < Windows; window++)
        {
            await ExpectAsync(LatticeErrorEnum.Unavailable, items.InsertAsync(Item(items, 10 + window, 1)).AsTask());
            Assert.Equal((LatticeDatabaseStateEnum.Ready, LatticeStatusReasonEnum.StoreNotConfirming),
                (master.State, master.GetLocalStatus().Reason));
            Assert.Equal(1, items.Get(Key(1))!.Get<int>("Quantity"));
            Assert.Null(items.Get(Key(2)));
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(TestWait.Bound)).State);
        }

        await stop.CancelAsync();
        await Task.WhenAll(impatient).WaitAsync(TestWait.Bound);
        TestContext.Current.TestOutputHelper?.WriteLine($"{refused} opens were refused.");
        Assert.Equal(number, await NumberAsync(server));
        Assert.False(repeat.IsCompleted, "The repeat ended while nothing confirmed.");
        var staying = stays ? await WaitingOpenAsync(server, server.ConnectionString, TestWait.Bound) : null;

        // The server learns only now that the vanished client is gone, and its process goes once it waits no more.
        proxy.Cut();
        await server.RequireStandbyAsync("");
        if (staying is not null && await Record.ExceptionAsync(() => staying.WaitAsync(TestWait.Bound)) is null)
        {
            // The other instance leads, and what the first one told as unknown is there.
            await using var second = await staying;
            await Record.ExceptionAsync(() => repeat.WaitAsync(TestWait.Bound));
            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The master goes on beside another one.");
            var taken = second.Set("Item");
            Assert.Equal(LatticeOperationStateEnum.Committed, (await second.GetOperationStatusAsync(id)).State);
            Assert.True((await taken.InsertAsync(Item(taken, 3, 3)).AsTask().WaitAsync(TestWait.Bound)).Changed);
            Assert.Equal([1, 2, 3], taken.Enumerate().Select(item => item.Get<int>("Product")).Order());
        }
        else
        {
            Assert.Equal(id, (await repeat.WaitAsync(TestWait.Bound)).OperationId);
            Assert.True((await items.InsertAsync(Item(items, 3, 3)).AsTask().WaitAsync(TestWait.Bound)).Changed);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.Equal(number, await NumberAsync(server));
        }

        await master.DisposeAsync();
        Assert.Equal([(1, 1), (2, 2), (3, 3)], (await StoredAsync(server.ConnectionString, Store)).Select(item => (item.Key, item.Value)).Order());
        Assert.Equal(3L, await server.AskAsync<long>($"SELECT count(*) FROM {Store}.receipts WHERE sequence IS NOT NULL"));
    }

    // An open whose server process has the lock and waits for the standby. The master has the lock at times, and the open is refused then.
    private static async Task<Task<ILatticeDatabase>> WaitingOpenAsync(PostgreSqlContainer server, string connectionString, TimeSpan timeout)
    {
        Task<ILatticeDatabase>? opening = null;
        await Eventually.HoldsAsync(async _ =>
        {
            if (opening is not { IsCompleted: false })
            {
                opening = OpenAsync(connectionString, timeout);
            }

            return await OpensWaitAsync(server) && !opening.IsCompleted;
        }, "No open waits for the standby.");
        return opening!;
    }

    private static Task<ILatticeDatabase> OpenAsync(string connectionString, TimeSpan timeout) => LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = new LatticePostgreSqlProvider(
            new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = $"{Store}_beside" }.ConnectionString, Store),
        OpenTimeout = timeout,
    }).AsTask();

    private static Task<bool> OpensWaitAsync(PostgreSqlContainer server) => server.AskAsync<bool>(
        $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE application_name = '{Store}_beside' AND wait_event = 'SyncRep')");

    private static Task<long> NumberAsync(PostgreSqlContainer server) => server.AskAsync<long>($"SELECT number FROM {Store}.leadership");

    private static async Task ExpectAsync(LatticeErrorEnum error, Task call)
    {
        var told = await Record.ExceptionAsync(() => call.WaitAsync(TestWait.Bound));
        Assert.True(told is LatticeException refusal && refusal.Error == error, $"The call was told {told?.ToString() ?? "a success"}, not {error}.");
    }
}
