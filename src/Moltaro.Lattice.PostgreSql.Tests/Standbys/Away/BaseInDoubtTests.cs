using Moltaro.Lattice.Engine;
using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// The connection of the base begins with a transaction that counts it. While the standby has not confirmed that one, the
// session relies on nothing of it, and the base is saved again once the standby is back.
[Collection<SharedPairCollection>]
public sealed class BaseInDoubtTests(SharedPair shared)
{
    [PostgreSqlTheory]
    [InlineData("connection_token", EndOfWaitEnum.ByItsToken)]
    [InlineData("connection_cancel", EndOfWaitEnum.ByAnAdministrator)]
    public async Task A_save_whose_new_connection_the_standby_did_not_confirm_fails_and_the_session_does_not_expect_that_connection_in_the_store(
        string store, EndOfWaitEnum end)
    {
        await using var standby = await RequiredStandby.OfAsync(shared);
        var first = standby.Pair.First;
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(first.ConnectionString, store), async (session, token) =>
        {
            await StoreChange.SendAsync(session, "commit", 1, token);
            var confirmed = await first.AskAsync<long>($"SELECT generation FROM {store}.base_position");
            await standby.LeaveAsync();

            WaitingCall.ExpectInDoubt("save",
                await WaitingCall.EndedAsync(standby.Pair, end, limit => StoreChange.SendAsync(session, "save", 1, limit), token));
            Assert.Equal(0, await first.AskAsync<long>($"SELECT count(*) FROM {store}.base"));

            // The store as a promoted standby would hold it, without the transaction it never confirmed.
            await standby.ReturnAsync();
            await first.ExecuteAsync($"UPDATE {store}.base_position SET generation = {confirmed}");
            Assert.True(await ProviderFailures.ConfirmAsync(session, token), "The session expects a transaction that was never confirmed.");
            await StoreChange.SendAsync(session, "save", 1, token);
            Assert.Equal(1, await first.AskAsync<long>($"SELECT count(*) FROM {store}.base"));
        }, create: true);
    }

    // After a failover without the change the session is healthy: it was never told that the store has it.
    [PostgreSqlTheory]
    [InlineData("save")]
    [InlineData("move")]
    public async Task A_session_does_not_expect_a_change_of_the_base_in_the_store_that_the_standby_did_not_confirm(string change)
    {
        var store = $"unexpected_{change}";
        await using var standby = await RequiredStandby.OfAsync(shared);
        var first = standby.Pair.First;
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(first.ConnectionString, store), async (session, token) =>
        {
            await WaitingCall.PrepareAsync(session, change, token);
            var confirmed = await first.AskAsync<long>($"SELECT generation FROM {store}.base_position");
            await standby.LeaveAsync();
            WaitingCall.ExpectInDoubt(change, await WaitingCall.EndedAsync(standby.Pair, EndOfWaitEnum.ByAnAdministrator,
                limit => StoreChange.SendAsync(session, change, 1, limit), token));

            await standby.ReturnAsync();
            await first.ExecuteAsync($"UPDATE {store}.base_position SET generation = {confirmed}");
            Assert.True(await ProviderFailures.ConfirmAsync(session, token), $"The session expects a {change} that was never confirmed.");
        }, create: true);
    }

    [PostgreSqlFact]
    public async Task A_checkpoint_fails_while_the_standby_is_away_and_the_next_one_of_the_same_master_succeeds_once_it_is_back()
    {
        const string Store = "base_checkpoint";
        await using var standby = await RequiredStandby.OfAsync(shared);
        var first = standby.Pair.First;
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = new LatticePostgreSqlProvider(first.ConnectionString, Store),
            Schema = DurableSchema.Compile(),
            LeadershipCheckInterval = TimeSpan.FromDays(1),
            CheckpointAge = TimeSpan.FromDays(1),
            PersistenceAttemptTimeout = TimeSpan.FromSeconds(1),
        }, new EngineTestInputs());
        await master.OpenAsync();
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        await standby.LeaveAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => master.CheckpointAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0m, await first.AskAsync<decimal>($"SELECT sequence FROM {Store}.base_position"));

        await standby.ReturnAsync();
        await master.CheckpointAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1m, await first.AskAsync<decimal>($"SELECT sequence FROM {Store}.base_position"));
        Assert.Equal(1, await first.AskAsync<long>($"SELECT count(*) FROM {Store}.base"));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }
}
