using Moltaro.Lattice.Engine;

namespace Moltaro.Lattice.Tests.Database;

// An application waits once per request for the position of its last write, then reads as usual
// (WaitForPositionAsync): the reads that follow on that node see every member of a batch published at
// that position, by key and by index, through a class and by name. A wait for a position ahead ends when
// its token is cancelled. A wait already satisfied is stated by PositionWaitsOnAMasterTests and IndexTests;
// its timeout and another history by WaitForPositionDeliveryTests.
public sealed class WaitOncePerRequestTests
{
    [Fact]
    public async Task Child_that_waited_once_for_the_position_of_a_batch_sees_every_member_by_key_and_by_index_through_a_class_and_by_name()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync();
        await master.Users().InsertAsync(new User { Id = 1, Name = "Ada", Email = "ada@example.org", Age = 36 });
        await master.Users().InsertAsync(new User { Id = 2, Name = "Grace", Email = "grace@example.org", Age = 45 });
        await master.Set("Setting").InsertAsync(SettingOf(master, "language", "en", 1));
        await using var child = await TestDatabases.OpenChildAsync(master);
        Task waiting;

        using (((EngineDatabase)child).SuspendApplying())
        {
            using var batch = master.CreateWriteBatch();
            batch.Insert(new User { Id = 3, Name = "Linus", Email = "linus@example.org", Age = 36 });
            batch.Replace(new User { Id = 1, Name = "Ada Lovelace", Email = "lovelace@example.org", Age = 36 });
            batch.Delete("User", 2L);
            batch.Insert(SettingOf(master, "theme", "dark", 2));
            var language = master.Set("Setting").CreateUpdate("language");
            language.Assign("Priority", 2);
            batch.Update(language);
            var published = await batch.CommitAsync();

            waiting = child.WaitForPositionAsync(published.Position).AsTask();

            Assert.False(waiting.IsCompleted);
        }

        await waiting;

        var users = child.Users();
        var records = child.Set("User");
        var settings = child.Set("Setting");

        Assert.Equal("Ada Lovelace", users.Get(1L)!.Name);
        Assert.Null(users.Get(2L));
        Assert.Equal("Linus", users.Get(3L)!.Name);
        Assert.Equal("Ada Lovelace", records.Get(1L)!["Name"]);
        Assert.Null(records.Get(2L));
        Assert.Equal("Linus", records.Get(3L)!["Name"]);
        Assert.Equal("dark", settings.Get("theme")!["Value"]);
        Assert.Equal(2, settings.Get("language")!["Priority"]);

        Assert.Equal([1L, 3L], users.Index("ByAgeAndName").Find(IndexKey.Equal(36)).Select(user => user.Id));
        Assert.Equal(1L, Assert.Single(users.Index("ByEmail").Find(IndexKey.Equal("lovelace@example.org"))).Id);
        Assert.Empty(users.Index("ByEmail").Find(IndexKey.Equal("ada@example.org")));
        Assert.Empty(records.Index("ByEmail").Find(IndexKey.Equal("grace@example.org")));
        Assert.Equal(3L, Assert.Single(records.Index("ByEmail").Find(IndexKey.Equal("linus@example.org"))).Get<long>("Id"));
        Assert.Equal(["language", "theme"], settings.Index("ByPriority").Find(IndexKey.Equal(2)).Select(setting => setting.Get<string>("Name")).Order());
        Assert.Empty(settings.Index("ByPriority").Find(IndexKey.Equal(1)));
    }

    [Fact]
    public async Task Wait_for_a_position_ahead_ends_with_OperationCanceledException_when_its_token_is_cancelled_on_a_master_and_on_a_child()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync();
        await using var child = await TestDatabases.OpenChildAsync(master);

        foreach (var node in new[] { master, child })
        {
            using var cancellation = new CancellationTokenSource();
            var waiting = node.WaitForPositionAsync(TestData.Ahead(node.Position), cancellationToken: cancellation.Token).AsTask();

            Assert.False(waiting.IsCompleted);

            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
    }

    private static LatticeRecord SettingOf(ILatticeDatabase database, string name, string value, int priority) =>
        new(database.Set("Setting").EntityType)
        {
            ["Name"] = name,
            ["Value"] = value,
            ["Priority"] = priority,
        };
}
