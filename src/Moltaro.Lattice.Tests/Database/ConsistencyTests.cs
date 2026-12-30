using Moltaro.Lattice.Engine;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Tests.Database;

// Positions: a node that has waited for a position never answers from older data. A write through a
// child returns once that child has applied it, without waiting for another child, and a timeout
// after the master committed it does not undo it (Q08.1.2 of the decision on replication and hosting,
// "Completion of a write forwarded through a child").
public sealed class ConsistencyTests
{
    [Fact]
    public async Task Every_result_carries_a_position()
    {
        await using var master = await TestData.OpenMasterAsync();
        var users = master.Set<User>();

        var inserted = await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        var found = users.TryGet(1, out _);
        var missing = users.TryGet(404, out _);
        var nothingDeleted = await users.DeleteAsync(404);
        var replaced = await users.ReplaceAsync(new User { Id = 1, Name = "Ada Lovelace" });

        Assert.True(inserted.Position.IsValid);
        Assert.True(found);

        // "Nothing to delete" is an answer too, as of a position.
        Assert.False(missing);
        Assert.False(nothingDeleted.Changed);
        Assert.NotEqual(inserted.Position, nothingDeleted.Position);

        // Every write moves the position, also one that changed nothing.
        Assert.NotEqual(inserted.Position, replaced.Position);
        Assert.Equal(replaced.Position, master.Position);
    }

    [Fact]
    public async Task Write_through_a_child_is_on_that_child_when_it_completes()
    {
        await using var master = await TestData.OpenMasterAsync(LoopbackAddresses.NextListenUri());
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var childUsers = child.Set<User>();

        for (var id = 1; id <= 200; id++)
        {
            var written = await childUsers.InsertAsync(new User { Id = id, Name = $"user {id}" });

            // No waiting: the child has it as soon as the write returns.
            Assert.NotNull(childUsers.Get(id));
            Assert.Equal(written.Position, child.Position);
        }
    }

    [Fact]
    public async Task Write_through_a_child_does_not_wait_for_another_child()
    {
        await using var master = await TestData.OpenMasterAsync(LoopbackAddresses.NextListenUri());
        await using var writing = await TestData.OpenChildAsync(master.ListenUri!);
        await using var lagging = await TestData.OpenChildAsync(master.ListenUri!);

        using (Lagging(lagging))
        {
            var written = await writing.Users().InsertAsync(new User { Id = 1, Name = "Ada" });

            Assert.Equal(written.Position, writing.Position);
            Assert.NotNull(writing.Users().Get(1));
            Assert.Null(lagging.Users().Get(1));
        }

        await MasterAndChild.EventuallyAsync(() => lagging.Users().Get(1) is not null);
    }

    [Fact]
    public async Task Write_through_a_child_cancelled_after_its_master_executed_it_returns_its_real_outcome()
    {
        await using var master = await TestData.OpenMasterAsync(LoopbackAddresses.NextListenUri());
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        using var cancellation = new CancellationTokenSource();
        Task<LatticeWriteResult> writing;

        using (Lagging(child))
        {
            writing = child.Users().InsertAsync(new User { Id = 1, Name = "Ada" }, cancellation.Token).AsTask();
            await MasterAndChild.EventuallyAsync(() => master.Users().Get(1) is not null);

            // The write was sent, and the master has executed it: the token is not looked at any more.
            await cancellation.CancelAsync();
        }

        var written = await writing;
        Assert.True(written.Changed);
        Assert.NotNull(child.Users().Get(1));
    }

    [Fact]
    public async Task Timeout_after_the_master_committed_does_not_undo_the_write()
    {
        await using var master = await TestData.OpenMasterAsync(LoopbackAddresses.NextListenUri());
        await using var child = await OpenChildAsync(master.ListenUri!, TimeSpan.FromMilliseconds(100));
        LatticeException exception;

        using (Lagging(child))
        {
            // The master commits; the child does not apply the write within its timeout.
            exception = await TestData.ExpectErrorAsync(
                LatticeErrorEnum.SynchronizationTimeout,
                () => child.Set<User>().InsertAsync(new User { Id = 1, Name = "Ada" }));

            // The failure says that the write is committed and where.
            Assert.Equal(master.Position, exception.CommittedPosition);
            Assert.NotNull(master.Set<User>().Get(1));

            // Submitting it again would be a second write, which the master refuses here as a duplicate.
            await TestData.ExpectErrorAsync(
                LatticeErrorEnum.DuplicateKey,
                () => master.Set<User>().InsertAsync(new User { Id = 1, Name = "Ada" }));
        }

        // Once the child has caught up, it finds the write there.
        await child.WaitForPositionAsync(exception.CommittedPosition!.Value, Bound);
        Assert.NotNull(child.Set<User>().Get(1));
    }

    [Fact]
    public async Task Child_that_has_the_position_serves_a_wait_for_it_after_its_master_is_gone()
    {
        var master = await TestData.OpenMasterAsync(LoopbackAddresses.NextListenUri());
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var written = await master.Set<User>().InsertAsync(new User { Id = 1, Name = "Ada" });
        await child.WaitForPositionAsync(written.Position);
        Assert.NotNull(child.Set<User>().Get(1));

        await master.CloseAsync();

        // The child is already at the position; no master is required for that.
        await child.WaitForPositionAsync(written.Position);
        Assert.NotNull(child.Set<User>().Get(1));
    }

    [Fact]
    public async Task Position_can_be_carried_to_another_process_as_text()
    {
        await using var master = await TestData.OpenMasterAsync(LoopbackAddresses.NextListenUri());
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var written = await master.Set<User>().InsertAsync(new User { Id = 1, Name = "Ada" });

        // What one request sends ...
        var text = written.Position.ToString();

        // ... the next request, anywhere, continues from.
        Assert.True(LatticePosition.TryParse(text, out var position));
        Assert.Equal(written.Position, position);
        await child.WaitForPositionAsync(LatticePosition.Parse(text));
        Assert.NotNull(child.Set<User>().Get(1));
    }

    [Fact]
    public void Only_a_real_position_is_accepted()
    {
        Assert.False(default(LatticePosition).IsValid);
        Assert.Equal("", default(LatticePosition).ToString());
        Assert.False(LatticePosition.TryParse(null, out _));
        Assert.False(LatticePosition.TryParse("", out _));
        Assert.False(LatticePosition.TryParse("not a position", out _));
        Assert.False(LatticePosition.TryParse("0000000000000000-0000000000000000-0000000000000005", out _));
        Assert.Throws<FormatException>(() => LatticePosition.Parse("12"));
    }

    [Fact]
    public void Waiting_is_always_finite()
    {
        foreach (var timeout in new[] { Timeout.InfiniteTimeSpan, TimeSpan.Zero, TimeSpan.MaxValue })
        {
            var options = new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                Schema = TestData.Schema,
                SynchronizationTimeout = timeout,
            };

            TestData.ExpectError(LatticeErrorEnum.InvalidConfiguration, options.Validate);
        }
    }

    // Holds back what the child receives from its master, the way a slow link would.
    private static IDisposable Lagging(ILatticeDatabase child) => ((EngineDatabase)child).SuspendApplying();

    private static ValueTask<ILatticeDatabase> OpenChildAsync(Uri masterUri, TimeSpan synchronizationTimeout) =>
        TestData.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = masterUri,
            SynchronizationTimeout = synchronizationTimeout,
        });
}
