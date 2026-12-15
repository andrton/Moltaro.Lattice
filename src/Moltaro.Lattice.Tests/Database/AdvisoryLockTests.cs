using Moltaro.Lattice.Engine;

namespace Moltaro.Lattice.Tests.Database;

public sealed class AdvisoryLockTests
{
    private const string Planned = "Advisory locks are not implemented yet.";
    private const string Team = "department:42";

    [Fact]
    public async Task Invalid_names_are_rejected_at_the_call()
    {
        await using var database = await TestData.OpenMasterAsync();
        var locks = database.Locks;

        Assert.Throws<ArgumentNullException>("name", () => { _ = locks.AcquireSharedAsync(null!); });
        Assert.Throws<ArgumentException>("name", () => { _ = locks.AcquireExclusiveAsync(""); });
        Assert.Throws<ArgumentException>("name", () => { _ = locks.TryAcquireSharedAsync(" \t\u2003"); });
        Assert.Throws<ArgumentException>("name", () => { _ = locks.TryAcquireExclusiveAsync("team:\ud800"); });
    }

    [Fact]
    public async Task An_override_outside_zero_through_one_day_is_rejected_at_the_call()
    {
        await using var database = await TestData.OpenMasterAsync();
        var locks = database.Locks;

        var tick = TimeSpan.FromTicks(1);
        var day = TimeSpan.FromDays(1);
        Assert.Throws<ArgumentOutOfRangeException>("timeout", () => { _ = locks.AcquireSharedAsync(Team, -tick); });
        Assert.Throws<ArgumentOutOfRangeException>("timeout", () => { _ = locks.AcquireExclusiveAsync(Team, Timeout.InfiniteTimeSpan); });
        Assert.Throws<ArgumentOutOfRangeException>("timeout", () => { _ = locks.TryAcquireSharedAsync(Team, day + tick); });
        Assert.Throws<ArgumentOutOfRangeException>("timeout", () => { _ = locks.TryAcquireExclusiveAsync(Team, TimeSpan.MaxValue); });
    }

    [Fact(Skip = Planned)]
    public async Task Each_reader_must_release_its_own_handle_before_a_writer_can_enter()
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback);
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var first = await child.Locks.AcquireSharedAsync(Team);
        var second = await child.Locks.TryAcquireSharedAsync(Team);
        Assert.NotNull(second);
        Assert.Equal(Team, second.Name);
        Assert.Equal(LatticeLockModeEnum.Shared, second.Mode);

        var lost = first.LockLostToken;
        await Task.WhenAll(first.DisposeAsync().AsTask(), first.DisposeAsync().AsTask());
        Assert.False(lost.IsCancellationRequested);
        Assert.Null(await child.Locks.TryAcquireExclusiveAsync(Team));
        Assert.Null(await master.Locks.TryAcquireExclusiveAsync(Team));

        await second.DisposeAsync();
        await using var writer = await master.Locks.TryAcquireExclusiveAsync(Team);
        Assert.NotNull(writer);
        Assert.Equal(LatticeLockModeEnum.Exclusive, writer.Mode);
        await first.DisposeAsync();
        Assert.Null(await child.Locks.TryAcquireSharedAsync(Team));
    }

    [Fact(Skip = Planned)]
    public async Task Even_the_same_caller_cannot_enter_again_while_holding_exclusive()
    {
        await using var database = await TestData.OpenMasterAsync();
        var locks = database.Locks;
        await using var holder = await locks.AcquireExclusiveAsync(Team);
        Assert.Null(await locks.TryAcquireSharedAsync(Team, TimeSpan.Zero));
        Assert.Null(await locks.TryAcquireExclusiveAsync(Team, TimeSpan.FromMilliseconds(10)));

        var blocked = locks.AcquireExclusiveAsync(Team, TimeSpan.Zero);
        var error = await Assert.ThrowsAsync<LatticeException>(() => blocked.AsTask());
        Assert.Equal(LatticeErrorEnum.LockAcquisitionTimeout, error.Error);

        await database.Set<User>().InsertAsync(new User { Id = 1, Name = "Ada" });
        Assert.Equal("Ada", database.Set<User>().Get(1L)!.Name);
    }

    [Fact(Skip = Planned)]
    public async Task Only_ordinally_equal_names_in_the_same_database_contend()
    {
        await using var master = await TestData.OpenMasterAsync();
        await using var other = await TestData.OpenMasterAsync();
        const string name = "caf\u00e9:\U0001F4C5";
        await using var holder = await master.Locks.AcquireExclusiveAsync(name);
        Assert.Equal(name, holder.Name);
        Assert.Null(await master.Locks.TryAcquireSharedAsync(new string(name.AsSpan())));

        await using var separate = await other.Locks.TryAcquireExclusiveAsync(name);
        Assert.NotNull(separate);
        foreach (var distinct in new[] { name.ToUpperInvariant(), name + " ", "cafe\u0301:\U0001F4C5" })
        {
            await using var grant = await master.Locks.TryAcquireExclusiveAsync(distinct);
            Assert.NotNull(grant);
            Assert.Equal(distinct, grant.Name);
        }
    }

    [Fact(Skip = Planned)]
    public async Task A_timed_try_waits_for_the_reader_and_then_takes_exclusive_ownership()
    {
        await using var database = await TestData.OpenMasterAsync();
        var locks = database.Locks;
        var reader = await locks.TryAcquireSharedAsync(Team, TestWait.Bound);
        Assert.NotNull(reader);
        Assert.Equal(LatticeLockModeEnum.Shared, reader.Mode);

        var waiting = locks.TryAcquireExclusiveAsync(Team, TestWait.Bound).AsTask();
        await WaitForQueuedWriterAsync(locks);
        Assert.False(waiting.IsCompleted);
        await reader.DisposeAsync();

        await using var writer = await waiting;
        Assert.NotNull(writer);
        Assert.Equal(LatticeLockModeEnum.Exclusive, writer.Mode);
        Assert.Null(await locks.TryAcquireSharedAsync(Team));
    }

    [Fact(Skip = Planned)]
    public async Task A_waiting_writer_holds_back_later_readers_until_cancelled()
    {
        await using var database = await TestData.OpenMasterAsync();
        var locks = database.Locks;
        using var cancellation = new CancellationTokenSource();
        await using var reader = await locks.AcquireSharedAsync(Team);
        var waiting = locks.AcquireExclusiveAsync(Team, TestWait.Bound, cancellation.Token);

        await WaitForQueuedWriterAsync(locks);
        Assert.Null(await locks.TryAcquireSharedAsync(Team));

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.AsTask());
        await using var anotherReader = await locks.TryAcquireSharedAsync(Team);
        Assert.NotNull(anotherReader);
    }

    // The first refusal proves the writer reached the queue behind our reader.
    private static async Task WaitForQueuedWriterAsync(ILatticeLocks locks)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        while (true)
        {
            await using var probe = await locks.TryAcquireSharedAsync(Team, limit.Token);
            if (probe is null)
            {
                return;
            }

            await Task.Yield();
        }
    }

    [Fact(Skip = Planned)]
    public async Task Cancellation_before_delivery_fails_the_task_but_after_delivery_leaves_ownership_alone()
    {
        await using var database = await TestData.OpenMasterAsync();
        using var cancellation = new CancellationTokenSource();
        await using var holder = await database.Locks.AcquireExclusiveAsync(Team, cancellation.Token);

        cancellation.Cancel();
        var cancelled = database.Locks.TryAcquireSharedAsync(Team, cancellation.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.AsTask());
        Assert.False(holder.LockLostToken.IsCancellationRequested);
        Assert.Null(await database.Locks.TryAcquireSharedAsync(Team));
    }

    [Fact(Skip = Planned)]
    public async Task An_exception_leaving_the_scope_releases_the_grant_and_preserves_the_failure()
    {
        await using var database = await TestData.OpenMasterAsync();
        var failure = new InvalidOperationException();

        async Task EditAsync()
        {
            await using var edit = await database.Locks.AcquireExclusiveAsync(Team);
            throw failure;
        }

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(EditAsync));
        await using var reader = await database.Locks.TryAcquireSharedAsync(Team);
        Assert.NotNull(reader);
    }

    [Fact(Skip = Planned)]
    public async Task An_available_name_can_be_taken_at_both_ends_of_the_override_range()
    {
        await using var database = await TestData.OpenMasterAsync();
        var tick = TimeSpan.FromTicks(1);
        var day = TimeSpan.FromDays(1);
        foreach (var timeout in new[] { TimeSpan.Zero, tick, day - tick, day })
        {
            await using var reader = await database.Locks.AcquireSharedAsync(Team, timeout);
            Assert.Equal(LatticeLockModeEnum.Shared, reader.Mode);
        }
    }

    [Fact(Skip = Planned)]
    public async Task An_immediate_try_after_close_fails_through_the_task_instead_of_reporting_contention()
    {
        await using var database = await TestData.OpenMasterAsync();
        var locks = database.Locks;
        await database.CloseAsync();

        var attempted = locks.TryAcquireExclusiveAsync(Team);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => attempted.AsTask());
    }

    [Fact(Skip = Planned)]
    public async Task An_immediate_try_on_a_child_waits_for_the_previous_holders_batch_and_indexes()
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback);
        await using var writing = await TestData.OpenChildAsync(master.ListenUri!);
        await using var reading = await TestData.OpenChildAsync(master.ListenUri!);
        var users = reading.Set<User>();
        var email = users.Index("ByEmail");
        const string address = "ada@example.org";

        Task<ILatticeLockHandle?> acquiring;
        using (((EngineDatabase)reading).SuspendApplying())
        {
            await using (var edit = await writing.Locks.AcquireExclusiveAsync(Team))
            {
                using var batch = writing.CreateWriteBatch();
                batch.Insert(new User { Id = 1, Name = "Ada", Email = address });
                batch.Insert(new User { Id = 2, Name = "Grace" });
                await batch.CommitAsync();
            }

            Assert.Null(users.Get(1L));
            Assert.Empty(email.Find(IndexKey.Equal(address)));
            acquiring = reading.Locks.TryAcquireSharedAsync(Team).AsTask();
            // The request may still be in transit. An engine test must also pause after the grant.
            Assert.False(acquiring.IsCompleted);
        }

        await using var read = await acquiring;
        Assert.NotNull(read);
        Assert.Equal("Ada", users.Get(1L)!.Name);
        Assert.Equal("Grace", users.Get(2L)!.Name);
        Assert.Equal(1L, Assert.Single(email.Find(IndexKey.Equal(address))).Id);
    }
}
