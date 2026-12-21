using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A faulted master serves nothing more, and it releases its store as soon as the turn in progress ends, without
// waiting to be closed: another master can take the store at once.
public sealed class FaultedMasterTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public async Task A_faulted_master_releases_its_store_before_it_is_closed_and_another_master_opens_it()
    {
        // Far above the bound of the wait for the release, so that no recovery and no attempt ends within it; the
        // leadership is checked once a day.
        var patience = TimeSpan.FromHours(1);
        var master = EngineDatabase.Create(
            Options(database.ConnectionString, "faulted", recovery: patience, attempt: patience), new EngineTestInputs());
        await using (master)
        {
            await master.OpenAsync();
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            master.ArmFault(EngineFaultPointEnum.DuringPublication);
            await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 2, 2)).AsTask());
            Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);

            await Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync("faulted"),
                "The faulted master kept its store.");
            await using var other = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceProvider = database.Provider("faulted"),
            });
            Assert.Equal(2, other.Set("Item").Enumerate().Count());
        }
    }
}
