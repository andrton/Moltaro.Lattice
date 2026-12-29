using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// What an application sees of its master while the server answers and confirms nothing, and that the same master goes on once
// the standby is back or was promoted.
[Collection<SharedPairCollection>]
public sealed class ServingWithoutStandbyTests(SharedPair shared)
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(1);

    // How soon an idle master notices that its connection was ended.
    private static readonly TimeSpan Check = TimeSpan.FromSeconds(1);

    private readonly List<LatticeOperationId> _ids = [];

    [PostgreSqlFact]
    public async Task A_master_serves_reads_and_confirms_no_write_while_the_standby_is_away_and_goes_on_when_it_is_back()
    {
        const string Store = "serving_return";
        await using var standby = await RequiredStandby.OfAsync(shared);
        await using var master = await LatticeDatabase.OpenAsync(Options(standby.Pair.First.ConnectionString, Store,
            recovery: TimeSpan.FromSeconds(5), capture: _ids.Add, attempt: Attempt));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        await standby.LeaveAsync();
        var (doubted, repeat) = await WriteWithoutStandbyAsync(standby.Pair, master);

        // A write that comes later is refused at the end of the next storage recovery wait. The repeat goes on waiting.
        await ExpectAsync(LatticeErrorEnum.Unavailable, items.InsertAsync(Item(items, 4, 4)).AsTask());
        Assert.False(repeat.IsCompleted, "The repeat ended while the standby was away.");
        ExpectServing(master);

        // Its commit stands on the first server, and the standby receives it when it is back.
        await standby.ReturnAsync();
        Assert.Equal(doubted, (await repeat.WaitAsync(TestWait.Bound)).OperationId);
        Assert.Equal(2, items.Get(Key(2))!.Get<int>("Quantity"));
        Assert.Equal(LatticeOperationStateEnum.Committed, (await master.GetOperationStatusAsync(doubted)).State);
        await ExpectGoesOnAsync(master, standby.Pair.First.ConnectionString, Store);
    }

    // The other open holds the store while it waits for the standby, longer than the storage recovery wait of the master.
    [PostgreSqlFact]
    public async Task A_master_serves_while_another_instance_waits_for_the_standby_with_its_open_and_goes_on_once_that_open_has_given_up()
    {
        const string Store = "beside_gives_up";
        await using var standby = await RequiredStandby.OfAsync(shared);
        await using var master = await LatticeDatabase.OpenAsync(Options(standby.Pair.First.ConnectionString, Store,
            recovery: TimeSpan.FromSeconds(5), interval: Check, attempt: Attempt));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        var opening = await OpenBesideAsync(standby, master, Store, TimeSpan.FromSeconds(20));

        await ExpectAsync(LatticeErrorEnum.Unavailable, items.InsertAsync(Item(items, 4, 4)).AsTask());
        Assert.False(opening.IsCompleted, "The open ended before the storage recovery wait of the master.");
        ExpectServing(master);

        await ExpectAsync(LatticeErrorEnum.Unavailable, opening);
        await standby.ReturnAsync();
        await items.InsertAsync(Item(items, 2, 2)).AsTask().WaitAsync(TestWait.Bound);
        await ExpectGoesOnAsync(master, standby.Pair.First.ConnectionString, Store);
    }

    [PostgreSqlFact]
    public async Task A_master_serves_until_another_instance_that_waited_for_the_standby_with_its_open_leads_the_store()
    {
        const string Store = "beside_leads";
        await using var standby = await RequiredStandby.OfAsync(shared);
        await using var master = await LatticeDatabase.OpenAsync(Options(standby.Pair.First.ConnectionString, Store,
            recovery: TimeSpan.FromSeconds(5), interval: Check, attempt: Attempt));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        var opening = await OpenBesideAsync(standby, master, Store, TestWait.Bound);
        await ExpectAsync(LatticeErrorEnum.Unavailable, items.InsertAsync(Item(items, 3, 3)).AsTask());
        ExpectServing(master);

        await standby.ReturnAsync();
        await using var second = await opening.WaitAsync(TestWait.Bound);

        // The master finds its store taken by its check or by this write, whichever is first. The write is not sent either way.
        await ExpectAsync(LatticeErrorEnum.Unavailable, items.InsertAsync(Item(items, 4, 4)).AsTask());
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);

        var taken = second.Set("Item");
        await taken.InsertAsync(Item(taken, 2, 2)).AsTask().WaitAsync(TestWait.Bound);
        Assert.Equal([1, 2], taken.Enumerate().Select(item => item.Get<int>("Quantity")).Order());
    }

    [PostgreSqlFact]
    public async Task A_master_serves_reads_and_confirms_no_write_while_the_standby_is_away_and_goes_on_there_after_its_promotion()
    {
        const string Store = "serving_promotion";
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();

        // The first server ends right after one storage recovery wait has ended, so the promotion has the next one.
        await using var master = await LatticeDatabase.OpenAsync(Options(pair.ConnectionString(primary: true), Store,
            recovery: TimeSpan.FromSeconds(15), capture: _ids.Add, attempt: Attempt));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        await pair.StopReceivingAsync();
        var (doubted, repeat) = await WriteWithoutStandbyAsync(pair, master);

        // The standby never received the write, which is gone with the first server.
        await pair.First.KillAsync();
        await pair.PromoteAsync();
        await ExpectAsync(LatticeErrorEnum.Unavailable, repeat);
        Assert.Null(items.Get(Key(2)));
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(doubted)).State);
        Assert.Equal(doubted, (await items.InsertAsync(Item(items, 2, 2), doubted).AsTask().WaitAsync(TestWait.Bound)).OperationId);
        await ExpectGoesOnAsync(master, pair.ConnectionString(primary: true), Store);
    }

    // The standby leaves, the idle master loses its connection, and another instance opens the store: returns that open once it
    // waits for the standby and the check of the master has noticed. A write before that would be sent over the lost connection
    // and be in doubt. The open finds the store held while the master tries to take it back, and is then made again.
    private static async Task<Task<ILatticeDatabase>> OpenBesideAsync(RequiredStandby standby, ILatticeDatabase master, string store,
        TimeSpan timeout)
    {
        var first = standby.Pair.First;
        var name = $"{store}_second";
        var second = new NpgsqlConnectionStringBuilder(first.ConnectionString) { ApplicationName = name };
        await standby.LeaveAsync();
        Assert.True(await PostgreSqlDatabase.EndLeadershipAsync(first.ConnectionString, store));
        Task<ILatticeDatabase>? opening = null;
        await Eventually.HoldsAsync(async _ =>
        {
            if (opening is not { IsCompleted: false })
            {
                opening = LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
                {
                    DatabaseName = TestOptions.DatabaseName,
                    PersistenceProvider = new LatticePostgreSqlProvider(second.ConnectionString, store),
                    OpenTimeout = timeout,
                }).AsTask();
            }

            return await first.AskAsync<bool>(
                $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE application_name = '{name}' AND wait_event = 'SyncRep')");
        }, "The other open does not wait for the standby.");
        await Eventually.HoldsAsync(() => master.GetLocalStatus().Reason == LatticeStatusReasonEnum.StoreNotConfirming,
            () => $"The master did not notice that it lost its connection: {master.State}, {master.GetLocalStatus().Reason}.");
        return opening!;
    }

    // Item 1 is stored, and the standby has just left. Item 2 is sent, item 3 waits behind it, and both are told at the end of
    // the storage recovery wait. Returns the ID of the write in doubt and a repeat of it, which waits.
    private async Task<(LatticeOperationId Doubted, Task<LatticeWriteResult> Repeat)> WriteWithoutStandbyAsync(StreamingPair pair, ILatticeDatabase master)
    {
        var items = master.Set("Item");
        var sent = items.InsertAsync(Item(items, 2, 2)).AsTask();
        var doubted = _ids[^1];
        await pair.UntilWaitingAsync(sent);
        var behind = items.InsertAsync(Item(items, 3, 3)).AsTask();
        await ExpectAsync(LatticeErrorEnum.IndeterminateOutcome, sent);
        await ExpectAsync(LatticeErrorEnum.Unavailable, behind);
        ExpectServing(master);

        var repeat = items.InsertAsync(Item(items, 2, 2), doubted).AsTask();
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(doubted)).State);
        return (doubted, repeat);
    }

    private static async Task ExpectAsync(LatticeErrorEnum error, Task write)
    {
        var told = await Record.ExceptionAsync(() => write.WaitAsync(TestWait.Bound));
        Assert.True(told is LatticeException refusal && refusal.Error == error, $"The write was told {told?.ToString() ?? "a success"}, not {error}.");
    }

    private static void ExpectServing(ILatticeDatabase master)
    {
        var status = master.GetLocalStatus();
        Assert.Equal(LatticeDatabaseStateEnum.Ready, status.State);
        Assert.Equal(LatticeStatusReasonEnum.StoreNotConfirming, status.Reason);
        var items = master.Set("Item");
        Assert.Equal(1, items.Get(Key(1))!.Get<int>("Quantity"));
        Assert.Null(items.Get(Key(2)));
    }

    // The refused writes never ran, and the same instance writes again. The store holds what the master shows once it is closed.
    private static async Task ExpectGoesOnAsync(ILatticeDatabase master, string connectionString, string store)
    {
        var items = master.Set("Item");
        Assert.Null(items.Get(Key(3)));
        Assert.Null(items.Get(Key(4)));
        await items.InsertAsync(Item(items, 3, 5)).AsTask().WaitAsync(TestWait.Bound);
        Assert.Equal([1, 2, 5], items.Enumerate().Select(item => item.Get<int>("Quantity")).Order());
        Assert.Equal(LatticeStatusReasonEnum.None, master.GetLocalStatus().Reason);

        await master.DisposeAsync();
        var stored = await StoredAsync(connectionString, store);
        Assert.Equal([(1, 1), (2, 2), (3, 5)], stored.Select(item => (item.Key, item.Value)).Order());
    }
}
