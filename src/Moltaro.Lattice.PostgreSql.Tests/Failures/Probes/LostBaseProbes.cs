using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Positions;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Probes against "the next master opens a store that lost commits and goes on with what it holds"
// (docs/guide/hosting.md, "Keeping data in PostgreSQL"), when the earlier master comes to save the base before it noticed
// the loss: in its close, or in the background, after which it faults at its next write as it has to.
public sealed class LostBaseProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_store_that_lost_a_commit_opens_with_what_it_holds_after_the_master_that_made_the_commit_came_to_save_the_base(bool inTheBackground)
    {
        var store = $"lost_base_{(inTheBackground ? "background" : "close")}";
        await using var standby = new Standby(database.ConnectionString, store);
        LatticePosition kept;
        await using (var first = await OpenAsync(store, TimeSpan.FromDays(1)))
        {
            // The close saves the item, so the standby holds it in the base.
            var items = first.Set("Item");
            kept = (await items.InsertAsync(Item(items, 1, quantity: 1))).Position;
        }

        Assert.Equal(1, await SavedAsync(store));
        await using (var earlier = await OpenAsync(store, inTheBackground ? TimeSpan.FromSeconds(5) : TimeSpan.FromDays(1)))
        {
            var items = earlier.Set("Item");
            await standby.KeepAsync();
            using var batch = earlier.CreateWriteBatch();
            batch.Upsert(Item(items, 1, quantity: 2));
            batch.Insert(Item(items, 2, quantity: 2));
            await batch.CommitAsync();
            await standby.FailOverAsync();
            Assert.Equal(1, await SavedAsync(store));

            if (inTheBackground)
            {
                await Eventually.HoldsAsync(async _ => earlier.GetLocalStatus().CheckpointFailures > 0 || await SavedAsync(store) > 1,
                    "The master tried to save no base.");
                var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 3, quantity: 3)).AsTask());
                Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            }
        }

        await using var master = await OpenAsync(store, TimeSpan.FromDays(1));

        Assert.Equal(PositionSequence.Of(kept), PositionSequence.Of(master.Position));
        Assert.Equal(1, Assert.Single(master.Set("Item").Enumerate())["Quantity"]);
    }

    private async Task<ILatticeDatabase> OpenAsync(string store, TimeSpan checkpointAge) => await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = database.Provider(store),
        Schema = DurableSchema.Compile(),
        PersistenceAttemptTimeout = TestWait.Bound,
        LeadershipCheckInterval = TimeSpan.FromDays(1),
        CheckpointAge = checkpointAge,
    });

    private async Task<long> SavedAsync(string store)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM {store}.base", connection);

        return (long)(await count.ExecuteScalarAsync())!;
    }
}
