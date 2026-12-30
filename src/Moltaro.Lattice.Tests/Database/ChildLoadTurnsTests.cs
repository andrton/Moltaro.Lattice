namespace Moltaro.Lattice.Tests.Database;

// A master loads at most ConcurrentChildLoadLimit children at once; a child beyond the limit waits for a
// turn and then loads (the remarks of LatticeDatabaseOptions.ConcurrentChildLoadLimit). Four children
// started together under a limit of one all open, each with the whole database of its master. A child
// that waits longer than its OpenTimeout for a turn, and what the master holds for a waiting child, are
// stated by the tests of the engine, which hold a load in the middle.
public sealed class ChildLoadTurnsTests
{
    [Fact]
    public async Task Children_started_together_beyond_the_limit_of_concurrent_loads_all_open_with_the_data_of_their_master()
    {
        await using var master = await TestDatabases.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = TestData.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            ConcurrentChildLoadLimit = 1,
        });
        var users = master.Users();
        await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        await users.InsertAsync(new User { Id = 2, Name = "Grace" });

        var children = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => TestDatabases.OpenChildAsync(master).AsTask()));

        try
        {
            foreach (var child in children)
            {
                Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
                Assert.Equal(master.Position, child.Position);
                Assert.Equal(["Ada", "Grace"], child.Users().Enumerate().OrderBy(user => user.Id).Select(user => user.Name));
            }
        }
        finally
        {
            foreach (var child in children)
            {
                await child.DisposeAsync();
            }
        }
    }
}
