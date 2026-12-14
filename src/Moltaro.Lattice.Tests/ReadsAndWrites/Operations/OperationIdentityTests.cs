using System.Collections.Concurrent;
using System.Diagnostics;
using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.ReadsAndWrites.Operations;

public sealed class OperationIdentityTests
{
    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_ordinary_write_has_its_own_id_even_without_an_observer_or_session(bool forwarded)
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync();
        await using var child = await TestDatabases.OpenChildAsync(master);
        var node = forwarded ? child : master;
        var records = node.Set("User");
        var users = node.Users();
        var session = new LatticeSession();

        var absent = await users.DeleteAsync(1L);
        var again = await users.DeleteAsync(1L);
        var named = await records.DeleteAsync(1L, session);
        var inserted = await users.InsertAsync(new User { Id = 1, Name = "Ada" }, session);
        var update = records.CreateUpdate(1L);
        update.Assign("Enabled", true);
        var edited = await update.CommitAsync();
        using var batch = node.CreateWriteBatch();
        batch.Delete<User>(1L);
        batch.Delete("User", 2L);
        var deleted = await batch.CommitAsync();

        LatticeWriteResult[] writes = [absent, again, named, inserted, edited, deleted];
        var ids = new HashSet<LatticeOperationId>();
        var positions = new HashSet<LatticePosition>();
        foreach (var write in writes)
        {
            Assert.True(write.OperationId.IsValid);
            Assert.True(ids.Add(write.OperationId));
            Assert.True(positions.Add(write.Position));
            var id = LatticeOperationId.Parse(write.OperationId.ToString());
            var status = await node.GetOperationStatusAsync(id);
            Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
            Assert.Equal(write, status.Result);
            Assert.Null(status.Error);
            Assert.Null(status.OperationIndex);
            Assert.Null(status.IndexName);
            Assert.Equal(write.OperationId == edited.OperationId ? [true] : Array.Empty<bool>(), status.CommandChanges);
        }

        Assert.Equal(inserted.Position, session.MinPosition);
        var replay = await records.DeleteAsync(1L, LatticeSession.ForRetry(absent.OperationId, session));
        Assert.Equal(absent, replay);
        Assert.False(replay.Changed);
        Assert.Equal(inserted.Position, session.MinPosition);
        Assert.Equal(deleted.Position, master.Position);
        var fresh = await records.DeleteAsync(1L, session);
        Assert.DoesNotContain(fresh.OperationId, ids);
    }

    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_calls_on_one_session_can_save_their_own_ids_before_submission(bool forwarded)
    {
        var request = new AsyncLocal<long>();
        var saved = new ConcurrentDictionary<long, LatticeOperationId>();
        using var both = new Barrier(2);
        void Save(LatticeOperationId id)
        {
            Assert.True(saved.TryAdd(request.Value, id));
            Assert.True(both.SignalAndWait(TestWait.Bound));
        }

        await using var master = await TestDatabases.OpenAsync(new LatticeDatabaseOptions
        {
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = TestData.Schema,
            ListenUri = MasterAndChild.Loopback,
            OperationSubmitting = forwarded ? _ => throw new InvalidOperationException("The child already captured the ID.") : Save,
        });
        await using var child = await TestDatabases.OpenAsync(new LatticeDatabaseOptions
        {
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
            OperationSubmitting = Save,
        });
        var node = forwarded ? child : master;
        var session = new LatticeSession();
        async Task<LatticeWriteResult> SubmitAsync(long key)
        {
            request.Value = key;
            using var batch = node.CreateWriteBatch();
            batch.Delete<User>(key);
            batch.Delete("User", key + 2);
            return await batch.CommitAsync(session);
        }

        var completed = await Task.WhenAll(Task.Run(() => SubmitAsync(1)), Task.Run(() => SubmitAsync(2))).WaitAsync(TestWait.Bound);
        Assert.Equal(saved[1], completed[0].OperationId);
        Assert.Equal(saved[2], completed[1].OperationId);
        Assert.NotEqual(saved[1], saved[2]);
        Assert.Equal(master.Position, session.MinPosition);
        using var replay = node.CreateWriteBatch();
        replay.Delete<User>(1L);
        replay.Delete("User", 3L);
        Assert.Equal(completed[0], await replay.CommitAsync(LatticeSession.ForRetry(saved[1], session)));
        Assert.Equal(2, saved.Count);
    }

    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_capture_fails_the_task_before_the_write_can_run(bool forwarded)
    {
        var failure = new InvalidOperationException("Cannot save the ID.");
        var saved = default(LatticeOperationId);
        void Fail(LatticeOperationId id)
        {
            saved = id;
            throw failure;
        }

        await using var master = await TestDatabases.OpenAsync(new LatticeDatabaseOptions
        {
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = TestData.Schema,
            ListenUri = MasterAndChild.Loopback,
            OperationSubmitting = forwarded ? null : Fail,
        });
        await using var child = await TestDatabases.OpenAsync(new LatticeDatabaseOptions
        {
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
            OperationSubmitting = Fail,
        });
        var node = forwarded ? child : master;
        var before = master.Position;
        var write = node.Users().InsertAsync(new User { Id = 1, Name = "Ada" });
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => write.AsTask()));
        Assert.True(saved.IsValid);
        var status = await master.GetOperationStatusAsync(saved);
        Assert.Equal(LatticeOperationStateEnum.Unknown, status.State);
        Assert.Null(status.Result);
        Assert.Null(status.Error);
        Assert.Null(status.CommandChanges);
        Assert.Equal(before, master.Position);
        Assert.Null(master.Users().Get(1));
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task Status_by_id_outlives_the_input_and_honours_cancellation_and_close()
    {
        await using var master = await TestDatabases.OpenMasterAsync();
        var (id, input, payload) = await SubmitAsync(master);
        // Let the completion callback release its stack before testing the receipt's ownership.
        var waiting = Stopwatch.StartNew();
        do
        {
            await Task.Yield();
            GC.Collect();
        }
        while ((input.IsAlive || payload.IsAlive) && waiting.Elapsed < TimeSpan.FromSeconds(3));

        Assert.False(input.IsAlive);
        Assert.False(payload.IsAlive);
        var cancelled = master.GetOperationStatusAsync(id, new CancellationToken(canceled: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.AsTask());
        var status = await master.GetOperationStatusAsync(id);
        Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
        Assert.Equal(id, status.Result?.OperationId);
        await master.CloseAsync();
        var closed = master.GetOperationStatusAsync(id);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => closed.AsTask());

        static async Task<(LatticeOperationId, WeakReference, WeakReference)> SubmitAsync(ILatticeDatabase database)
        {
            var settings = database.Set("Setting");
            var input = new LatticeRecord(settings.EntityType)
            {
                ["Name"] = "theme",
                ["Value"] = "light",
                ["Priority"] = 1,
                ["Payload"] = new byte[4096],
            };
            var result = await settings.InsertAsync(input);
            return (result.OperationId, new WeakReference(input), new WeakReference(input["Payload"]));
        }
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task Neither_lookup_nor_retry_can_move_an_id_to_another_history()
    {
        await using var first = await TestDatabases.OpenMasterAsync();
        var original = await first.Users().DeleteAsync(1L);
        await first.CloseAsync();
        await using var second = await TestDatabases.OpenListeningMasterAsync();
        await using var child = await TestDatabases.OpenChildAsync(second);
        var initial = second.Position;
        foreach (var node in new[] { second, child })
        {
            var lookup = node.GetOperationStatusAsync(original.OperationId);
            var error = await Assert.ThrowsAsync<LatticeException>(() => lookup.AsTask());
            Assert.Equal(LatticeErrorEnum.HistoryMismatch, error.Error);
            var retry = node.Users().DeleteAsync(1L, LatticeSession.ForRetry(original.OperationId));
            await TestData.ExpectErrorAsync(LatticeErrorEnum.HistoryMismatch, () => retry);
            Assert.Equal(initial, second.Position);
        }
    }
}
