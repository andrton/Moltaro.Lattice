namespace Moltaro.Lattice.Tests.Database;

// A master has already applied the positions it gives out and can serve a wait for any of them
// at once (docs/decisions/replication-and-hosting.md, "Read consistency boundaries"). Waiting for
// a position from another database history is HistoryMismatch.
//
// A position of the history of the database that is ahead of it, which only a caller can make up, is
// what WaitForPositionAsync describes: the wait lasts until the instance has applied the position,
// and ends with SynchronizationTimeout when that does not happen in time. A test makes one up from
// the text of a position (TestData.Ahead).
public sealed class PositionWaitsOnAMasterTests
{
    [Fact]
    public async Task Waiting_for_a_position_the_master_gave_out_completes_at_once()
    {
        await using var database = await TestDatabases.OpenMasterAsync();
        var users = database.Set<User>();
        var start = database.Position;
        var first = await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        var second = await users.DeleteAsync(1);

        foreach (var position in new[] { start, first.Position, second.Position, database.Position })
        {
            ExpectCompletedAtOnce(database.WaitForPositionAsync(position));
            ExpectCompletedAtOnce(database.WaitForPositionAsync(position, TimeSpan.FromMilliseconds(1)));
        }

        static void ExpectCompletedAtOnce(ValueTask wait)
        {
            Assert.True(wait.IsCompletedSuccessfully);
            wait.GetAwaiter().GetResult();
        }
    }

    [Fact]
    public async Task Wait_for_a_position_ahead_of_the_master_lasts_until_a_write_reaches_it_or_ends_with_SynchronizationTimeout()
    {
        await using var database = await TestDatabases.OpenMasterAsync();
        var users = database.Set<User>();
        await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        var ahead = TestData.Ahead(database.Position);

        // No write reaches it: the wait ends by its timeout, however short.
        var timedOut = await Assert.ThrowsAsync<LatticeException>(async () => await database.WaitForPositionAsync(ahead, TimeSpan.FromMilliseconds(1)));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, timedOut.Error);

        // With a timeout long enough the wait lasts until the next write, which reaches it.
        var waiting = database.WaitForPositionAsync(ahead, TimeSpan.FromMinutes(1)).AsTask();
        Assert.False(waiting.IsCompleted);

        await users.ReplaceAsync(new User { Id = 1, Name = "Ada Lovelace" });

        await waiting;
    }

    [Fact]
    public async Task Position_of_another_database_history_is_HistoryMismatch()
    {
        await using var database = await TestDatabases.OpenMasterAsync();
        await using var other = await TestDatabases.OpenMasterAsync();
        var foreign = (await other.Set<User>().InsertAsync(new User { Id = 1, Name = "Ada" })).Position;

        var wait = await Assert.ThrowsAsync<LatticeException>(async () => await database.WaitForPositionAsync(foreign));

        Assert.Equal(LatticeErrorEnum.HistoryMismatch, wait.Error);

        // The default value is no position at all.
        await Assert.ThrowsAsync<ArgumentException>(async () => await database.WaitForPositionAsync(default(LatticePosition)));
    }
}
