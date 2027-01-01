using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// PostgreSQL rolls a group back with an error while the master still leads its store: the write is refused,
// nothing of it is stored, not even a receipt, the master stays Ready, and the next write and the same
// request again succeed. A trigger on the receipts makes the store refuse.
public sealed class DefiniteRollbackTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // Set in the flow of a call, whose errors do not name its store otherwise: other tests run at the same time.
    private static readonly AsyncLocal<string?> Calling = new();

    [PostgreSqlFact]
    public async Task A_group_postgresql_rolled_back_leaves_the_master_ready_and_stores_nothing()
    {
        var ids = new List<LatticeOperationId>();
        await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "rolled_back", capture: ids.Add)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, "rolled_back", "commit");

            var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 2, 2)).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.Null(items.Get(Key(2)));

            await refusal.LiftAsync();
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(ids[1])).State);
            await items.InsertAsync(Item(items, 3, 3));
            var again = await items.InsertAsync(Item(items, 2, 2), ids[1]);
            Assert.Equal(ids[1], again.OperationId);
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 3 }, await StoredAsync(database.ConnectionString, "rolled_back"));
    }

    // The cancel meets the group before its COMMIT, so the error is the store's word that nothing changed, and nothing is left on
    // the connection that could meet a later write.
    [PostgreSqlFact]
    public async Task A_write_that_an_administrator_cancels_is_refused_and_the_master_goes_on_over_the_same_connection()
    {
        const string Store = "administrator";
        await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, Store, attempt: TestWait.Bound)))
        {
            var items = master.Set("Item");
            var leader = await database.LeadershipBackendAsync(Store);
            await using var gate = await StoreGate.OpenAsync(database.ConnectionString);
            await gate.HoldAsync($"{Store}.receipts");
            var write = items.InsertAsync(Item(items, 1, 1)).AsTask();
            Assert.Equal(leader.Pid, await gate.UntilHeldAsync(write));

            Assert.True(await database.AskAsync<bool>($"SELECT pg_cancel_backend({leader.Pid})"));
            var refused = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(TestWait.Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            await gate.ReleaseAsync();

            await items.InsertAsync(Item(items, 2, 2));
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.Equal(leader, await database.LeadershipBackendAsync(Store));
        }

        Assert.Equal([2], (await StoredAsync(database.ConnectionString, Store)).Keys);
    }

    // The provider takes an error for the store's word when the driver names a statement for it, the COMMIT included, whether
    // the call has error barriers or not; an error that follows a commit that stands has none (CommittedErrorProbes).
    [PostgreSqlTheory]
    [InlineData("commit", 1, nameof(RefusedAtEnum.LastStatement))]
    [InlineData("commit", 5, nameof(RefusedAtEnum.LastStatement))]
    [InlineData("save", 1, nameof(RefusedAtEnum.LastStatement))]
    [InlineData("save", 5, nameof(RefusedAtEnum.LastStatement))]
    [InlineData("move", 0, nameof(RefusedAtEnum.LastStatement))]
    [InlineData("commit", 1, nameof(RefusedAtEnum.Commit))]
    [InlineData("commit", 5, nameof(RefusedAtEnum.Commit))]
    [InlineData("save", 1, nameof(RefusedAtEnum.Commit))]
    [InlineData("save", 5, nameof(RefusedAtEnum.Commit))]
    [InlineData("move", 0, nameof(RefusedAtEnum.Commit))]
    public async Task A_change_refused_at_its_last_statement_or_at_its_COMMIT_names_it_reports_Unavailable_and_changes_nothing(
        string change, int values, string at)
    {
        var refusedAt = Enum.Parse<RefusedAtEnum>(at);
        var store = $"{at}_{change}_{values}".ToLowerInvariant();
        await using var reading = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => reading.OpenAsync(TestContext.Current.CancellationToken));
        await ProviderWrites.InSessionAsync(database.Provider(store), async (session, token) =>
        {
            await StoreChange.PrepareAsync(session, change, token);
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, store, change, refusedAt, values);

            var refused = await Assert.ThrowsAsync<LatticeException>(() => StoreChange.SendAsync(session, change, values, token));
            var named = refusedAt == RefusedAtEnum.Commit ? "COMMIT" : $"\"{store}\".{StoreChange.LastRowsOf(change).Table}";
            Assert.Contains(named, StoreChange.StatementOf(refused));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.Equal(0, await StoreChange.StoredAsync(reading, store, change));

            await refusal.LiftAsync();
            await StoreChange.SendAsync(session, change, values, token);
        }, create: true);
    }

    // The connection ends once the refusal is read, before the provider has rolled the transaction back.
    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("save")]
    [InlineData("move")]
    public async Task A_change_refused_as_its_connection_ended_reports_Unavailable_and_the_session_makes_it_once_it_leads(string change)
    {
        var store = $"refused_{change}";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderLosses.RefusedChangeAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), change, async send =>
        {
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, store, change);
            try
            {
                await refusal.WhenReadAsync(proxy.Cut, send);
            }
            finally
            {
                proxy.Restore();
                await refusal.LiftAsync();
            }
        });
    }

    // PostgreSQL can report an error for a COMMIT that stands; its process then ends and answers nothing more. So the
    // refusal of a COMMIT proves a rollback only by the answer to the ROLLBACK after it, which the end of the connection or
    // of the attempt prevents here (docs/design/milestone-1-engine-contract.md, How a failure of the store ends).
    [PostgreSqlTheory]
    [InlineData("commit", 1, true)]
    [InlineData("commit", 5, true)]
    [InlineData("save", 1, true)]
    [InlineData("save", 5, true)]
    [InlineData("move", 0, true)]
    [InlineData("commit", 1, false)]
    [InlineData("commit", 5, false)]
    [InlineData("save", 1, false)]
    [InlineData("save", 5, false)]
    [InlineData("move", 0, false)]
    public async Task A_change_refused_at_its_COMMIT_whose_ROLLBACK_gets_no_answer_reports_IndeterminateOutcome(string change, int values, bool cut)
    {
        var store = $"unproved_{change}_{values}_{(cut ? "cut" : "token")}";
        await using var reading = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => reading.OpenAsync(TestContext.Current.CancellationToken));
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            await StoreChange.PrepareAsync(session, change, token);
            var refusal = await StoreRefusal.OfAsync(database.ConnectionString, store, change, RefusedAtEnum.Commit);
            var transactions = await StoreChange.BaseTransactionsAsync(reading, store);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);

            var unknown = await Assert.ThrowsAsync<LatticeException>(() => refusal.WhenReadAsync(cut ? proxy.Cut : attempt.Cancel,
                () => StoreChange.SendAsync(session, change, values, attempt.Token)));
            proxy.Restore();
            await refusal.LiftAsync();
            var stored = await StoreChange.StoredAsync(reading, store, change);
            var counted = await StoreChange.BaseTransactionsAsync(reading, store) - transactions;
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));

            if (change == "move" && !cut)
            {
                // It returns at its token, whatever the driver has read by then: its cause is the token alone.
                Assert.Null(Assert.IsType<OperationCanceledException>(unknown.InnerException).InnerException);
            }
            else
            {
                Assert.Equal("COMMIT", StoreChange.StatementOf(unknown));
            }

            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, unknown.Error);
            Assert.Equal(0, stored);

            // Of the base the store counts the connection, which is a transaction of its own, and not the refused call.
            Assert.Equal(change == "commit" ? 0 : 1, counted);
            await StoreChange.SendAsync(session, change, values, token);
        }, create: true);
    }

    // Another master has advanced the leadership number, so the check that begins the call fails, and the connection ends
    // with that refusal: the session cannot read any more why, and it no longer leads.
    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("save")]
    [InlineData("move")]
    public async Task A_change_refused_by_the_check_of_the_leadership_as_its_connection_ended_reports_LeadershipLost(string change)
    {
        var store = $"superseded_{change}";
        await using var reading = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => reading.OpenAsync(TestContext.Current.CancellationToken));
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            // A change before it has opened the connection of the base, which checks the leadership too.
            await StoreChange.PrepareAsync(session, "move", token);
            await session.SaveBaseAsync(new long[] { 1 }, default, ProgressReports.Ignored, token);
            await using (var advance = new NpgsqlCommand($"UPDATE {store}.leadership SET number = number + 1", reading))
            {
                await advance.ExecuteNonQueryAsync(token);
            }

            Calling.Value = store;
            var lost = await Assert.ThrowsAsync<LatticeException>(() => ReadError.DuringAsync(
                error => Calling.Value == store && error.SqlState == PostgresErrorCodes.InvalidTextRepresentation, proxy.Cut,
                () => change == "commit"
                    ? session.CommitAsync(1, 1, new byte[] { 1 }, default, ProgressReports.Ignored, token).AsTask()
                    : StoreChange.SendAsync(session, change, 1, token)));
            proxy.Restore();
            var leads = await ProviderFailures.ConfirmAsync(session, token);

            Assert.Equal((LatticeErrorEnum.LeadershipLost, false), (lost.Error, leads));
        }, create: true);
    }

    // The control row is refused for lack of room, not by its check, and the driver ends the connection with such an error.
    [PostgreSqlFact]
    public async Task A_group_whose_control_row_the_store_has_no_room_for_is_refused_once_and_leaves_the_master_Ready()
    {
        const string Store = "no_room";
        var watched = new WatchedProvider(new LatticePostgreSqlProvider(database.ConnectionString, Store), 0);
        await using var master = await LatticeDatabase.OpenAsync(
            Options(database.ConnectionString, Store, recovery: TimeSpan.FromSeconds(5), provider: watched));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        var refusal = await StoreRefusal.OfAsync(database.ConnectionString, Store, "commit", RefusedAtEnum.ControlRow, code: PostgresErrorCodes.DiskFull);
        var sent = watched.Calls;

        var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 2, 2)).AsTask().WaitAsync(TestWait.Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(1, watched.Calls - sent);
        await refusal.LiftAsync();
        Assert.True((await items.InsertAsync(Item(items, 2, 2)).AsTask().WaitAsync(TestWait.Bound)).Changed);
    }
}
