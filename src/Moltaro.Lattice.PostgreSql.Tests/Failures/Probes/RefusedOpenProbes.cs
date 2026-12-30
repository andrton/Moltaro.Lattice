using System.Diagnostics;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Probes of the breaker against "a refused open leaves the store unchanged, its leadership number included, and
// free" (docs/work/epic-1/sprints/s33h.md, breaker target 3; ILatticePersistenceProvider.OpenAsync): the store of a
// refused open is free when the open returns, whatever the check threw, the check runs while the open holds the store,
// and no race of a refused open with another open or with the return of a running master moves the leadership number
// or the data.
public sealed class RefusedOpenProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const int Rounds = 30;

    // The refused opens of the probe of the lock. Measured on Docker for Windows: of 30 refused opens, 0 to 6 left the
    // lock held, and 1 run in 20 found none.
    private const int Refusals = 100;

    // Whatever the check throws reaches the caller as it was thrown, and the store keeps its number and opens again.
    [PostgreSqlFact]
    public async Task An_exception_of_any_type_from_the_check_reaches_the_caller_unchanged_and_leaves_the_number()
    {
        const string store = "any_exception";
        await CreateAsync(store);
        var provider = database.Provider(store);
        var number = await database.LeadershipNumberAsync(store);
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var thrown = new InvalidOperationException("Not a refusal of the engine.");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.OpenAsync(null, _ => throw thrown, 0, limit.Token).AsTask());

        Assert.Same(thrown, refused);
        Assert.Equal(number, await database.LeadershipNumberAsync(store));
        await using var reopened = await OpenAsync(store, TestOptions.DatabaseName);
        Assert.Equal((number >> 32) + 1, await database.LeadershipNumberAsync(store) >> 32);
    }

    // A check that cancels the open it runs in: the open ends as cancelled, the number is unchanged and the store
    // opens again. A cancelled open only drops its connection, so the lock may be held a moment after it returns: the
    // store opens again once the lock is let go.
    [PostgreSqlFact]
    public async Task A_check_during_which_the_open_is_cancelled_leaves_the_number_and_the_store_opens_again()
    {
        const string store = "cancelled_check";
        await CreateAsync(store);
        var provider = database.Provider(store);
        var number = await database.LeadershipNumberAsync(store);
        using var cancelled = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.OpenAsync(null, _ => cancelled.Cancel(), 0, cancelled.Token).AsTask());

        Assert.Equal(number, await database.LeadershipNumberAsync(store));
        await FreeAsync(store);
        await using var reopened = await OpenAsync(store, TestOptions.DatabaseName);
    }

    // While a slow check holds the store, another open is refused as occupied, and the open of the slow check then
    // goes on and leads the store.
    [PostgreSqlFact]
    public async Task A_slow_check_holds_the_store_and_its_open_then_leads_it()
    {
        const string store = "slow_check";
        await CreateAsync(store);
        var provider = database.Provider(store);
        var number = await database.LeadershipNumberAsync(store);
        using var limit = new CancellationTokenSource(TestWait.Bound);
        using var checking = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var slow = Task.Run(() => provider.OpenAsync(null, _ =>
        {
            checking.Set();
            release.Wait(limit.Token);
        }, 0, limit.Token).AsTask());
        Assert.True(checking.Wait(TestWait.Bound));

        var occupied = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(null, AnyCatalog.Accepted, 0, limit.Token).AsTask());
        Assert.Equal(LatticeErrorEnum.Unavailable, occupied.Error);
        Assert.Equal(number, await database.LeadershipNumberAsync(store));

        release.Set();
        var session = await slow.WaitAsync(TestWait.Bound);
        await session.CloseAsync(limit.Token);
        Assert.Equal((number >> 32) + 1, await database.LeadershipNumberAsync(store) >> 32);
    }

    // Two masters of two names open one existing store at once, round after round: the one of another name never
    // leads it, the number moves only with the opens of the stored name, and the data stays.
    [PostgreSqlFact]
    public async Task Two_masters_of_two_names_opening_one_store_at_once_move_the_number_only_for_the_stored_name()
    {
        const string store = "two_at_once";
        var position = await CreateAsync(store);
        var number = await database.LeadershipNumberAsync(store);

        for (var round = 0; round < Rounds; round++)
        {
            using var start = new Barrier(2);
            var right = Task.Run(async () =>
            {
                start.SignalAndWait(TestWait.Bound);
                return await OpenAsync(store, TestOptions.DatabaseName);
            });
            var wrong = Task.Run(async () =>
            {
                start.SignalAndWait(TestWait.Bound);
                return await OpenAsync(store, DatabaseNames.Other);
            });

            try
            {
                await using var master = await right;
                Assert.Equal(position, master.Position);
                var taken = await database.LeadershipNumberAsync(store);
                Assert.Equal((number >> 32) + 1, taken >> 32);
                number = taken;
            }
            catch (LatticeException error) when (error.Error == LatticeErrorEnum.Unavailable)
            {
                // The open of the other name held the store at that moment.
            }

            var refusal = await Assert.ThrowsAsync<LatticeException>(() => wrong);
            Assert.True(refusal.Error is LatticeErrorEnum.InvalidConfiguration or LatticeErrorEnum.Unavailable, refusal.ToString());
            Assert.Equal(number, await database.LeadershipNumberAsync(store));
        }
    }

    // A running master whose leadership connection was ended takes its store back at a write while an open of another
    // name, or of another schema, is refused: the open is held inside the check, the store held, until the write
    // begins, so that the refusal and the release of the store race the master's taking back. Round after round the
    // number stays and the master writes on.
    [PostgreSqlTheory]
    [InlineData("racing_name", true)]
    [InlineData("racing_schema", false)]
    public async Task A_refused_open_racing_the_return_of_a_running_master_never_ends_that_master(string store, bool otherName)
    {
        await using var billing = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = DatabaseNames.Other,
            PersistenceProvider = database.Provider(store),
            Schema = DurableSchema.Compile(),
            LeadershipCheckInterval = TimeSpan.FromDays(1),
        });
        var items = billing.Set("Item");
        await items.InsertAsync(FailureMaster.Item(items, 1, 1));
        var number = await database.LeadershipNumberAsync(store);
        var rounds = 0;
        var refusals = 0;
        var racing = Stopwatch.StartNew();

        // An open finds the store held when the master's own work, which runs once a generation duration, took it back
        // first; the rounds then go on until one reached the check, within the bound of a test wait.
        while (rounds < Rounds || (refusals == 0 && racing.Elapsed < TestWait.Bound))
        {
            Assert.True(await database.EndLeadershipAsync(store));

            var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var writing = new ManualResetEventSlim();
            var open = Task.Run(async () =>
            {
                await using var opened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
                {
                    DatabaseName = otherName ? TestOptions.DatabaseName : DatabaseNames.Other,
                    PersistenceProvider = new HeldCheckProvider(database.Provider(store), () =>
                    {
                        checking.SetResult();
                        writing.Wait(TestWait.Bound);
                    }),
                    Schema = DurableSchema.Compile(quantity: otherName ? "Int32" : "Int64"),
                    OpenTimeout = TestWait.Bound,
                });
            });

            // The write begins once the open is inside the check, and the check goes on at the same moment.
            await Task.WhenAny(checking.Task, open).WaitAsync(TestWait.Bound);
            writing.Set();
            await items.InsertAsync(FailureMaster.Item(items, 2 + rounds, rounds)).AsTask().WaitAsync(TestWait.Bound);

            var refusal = await Assert.ThrowsAsync<LatticeException>(() => open.WaitAsync(TestWait.Bound));
            if (checking.Task.IsCompleted)
            {
                Assert.Equal(otherName ? LatticeErrorEnum.InvalidConfiguration : LatticeErrorEnum.InvalidSchema, refusal.Error);
                refusals++;
            }
            else
            {
                Assert.Equal(LatticeErrorEnum.Unavailable, refusal.Error);
            }

            Assert.Equal(LatticeDatabaseStateEnum.Ready, billing.State);
            Assert.Equal(number, await database.LeadershipNumberAsync(store));
            rounds++;
        }

        Assert.Equal(1 + rounds, items.Enumerate().Count());
        Assert.True(refusals > 0, "No round reached the check within the bound: every open found the store held.");
    }

    // The provider releases the store before it rethrows the refusal of the check: right after the refused open has
    // returned, a connection already open finds no session holding the advisory lock of the store, which the provider
    // takes (the key "LATT" and the OID of the schema), and an open made at that moment would take it.
    [PostgreSqlFact]
    public async Task The_advisory_lock_of_a_store_is_free_when_a_refused_open_returns()
    {
        const string store = "lock_after_refusal";
        await CreateAsync(store);

        await ExpectFreeAfterFailedOpensAsync(store,
            _ => throw new LatticeException(LatticeErrorEnum.InvalidConfiguration, "Refused by the probe."), LatticeErrorEnum.InvalidConfiguration);
    }

    // The same for an open that failed by itself once it held the store: it found another layout, or the server refused a
    // statement and with it the whole transaction. A retry at that moment is told what is wrong with the store, and not
    // that another master owns it.
    [PostgreSqlTheory]
    [InlineData("lock_after_layout", "ALTER TABLE lock_after_layout.catalog ADD COLUMN version integer")]
    [InlineData("lock_after_statement", "ALTER TABLE lock_after_statement.leadership ADD CONSTRAINT stop CHECK (number >> 32 = 1)")]
    public async Task The_advisory_lock_of_a_store_is_free_when_an_open_that_failed_after_it_took_the_lock_returns(string store, string damage)
    {
        await CreateAsync(store);
        await using (var connection = new NpgsqlConnection(database.ConnectionString))
        {
            await SystemPort.AskAsync(() => connection.OpenAsync());
            await using var command = new NpgsqlCommand(damage, connection);
            await command.ExecuteNonQueryAsync();
        }

        await ExpectFreeAfterFailedOpensAsync(store, _ => { }, LatticeErrorEnum.Unavailable);
    }

    // Each of many opens fails with the error, and right after each a connection that is already open finds the lock free.
    private async Task ExpectFreeAfterFailedOpensAsync(string store, Action<ReadOnlyMemory<byte>> check, LatticeErrorEnum error)
    {
        var provider = database.Provider(store);
        await using var watcher = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => watcher.OpenAsync());
        await using var held = new NpgsqlCommand(PostgreSqlDatabase.StoreLockHeld, watcher);
        held.Parameters.AddWithValue(store);
        await held.PrepareAsync();
        var stillHeld = 0;
        var round = 0;

        // Whatever else fails in a round, its failure names the round and the locks seen held before it.
        try
        {
            for (; round < Refusals; round++)
            {
                // A bound for each open: on a busy machine the opens together take longer than one bound.
                using var limit = new CancellationTokenSource(TestWait.Bound);
                var failure = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(null, check, 0, limit.Token).AsTask());
                Assert.Equal(error, failure.Error);

                if ((bool)(await held.ExecuteScalarAsync())!)
                {
                    stillHeld++;
                }
            }
        }
        catch (Exception failure)
        {
            Assert.Fail($"Round {round + 1} of {Refusals} failed after {stillHeld} rounds had found the lock of the store still held after the refused open had returned: {failure}");
        }

        Assert.True(stillHeld == 0, $"In {stillHeld} of {Refusals} rounds the lock of the store was still held after the refused open had returned.");
    }

    // A master of the name of the tests creates the store and writes three items; the position of the last.
    private async Task<LatticePosition> CreateAsync(string store)
    {
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = database.Provider(store),
            Schema = DurableSchema.Compile(),
        });
        var items = master.Set("Item");
        for (var product = 1; product <= 3; product++)
        {
            await items.InsertAsync(FailureMaster.Item(items, product, product));
        }

        return master.Position;
    }

    // Until no session holds the lock of the store, within the bound of a test wait.
    private Task FreeAsync(string store) =>
        Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync(store), $"A session still held the lock of the store {store}.");

    private Task<ILatticeDatabase> OpenAsync(string store, string databaseName, LatticeSchema? schema = null) =>
        LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = databaseName,
            PersistenceProvider = database.Provider(store),
            Schema = schema,
            OpenTimeout = TestWait.Bound,
        }).AsTask().WaitAsync(TestWait.Bound);
}
