using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Views;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Operations;

public sealed class OperationRecoveryTests
{
    [Fact]
    public async Task A_veto_cannot_replace_the_recovery_id_on_an_earlier_indeterminate_error()
    {
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var audit = await OpenAsync(new ControlledTime(), value => id = value, storage);
        var pending = audit.Set("Piece").DeleteAsync(1L).AsTask();
        var dispatched = await storage.NextAsync();
        dispatched.Fail(new IOException("Lost confirmation"));
        var failure = await Assert.ThrowsAsync<LatticeException>(() => pending.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
        Assert.Equal(id, failure.OperationId);

        await using var node = await OpenAsync(new ControlledTime(), _ => throw failure);
        var before = node.Position;
        var veto = await Assert.ThrowsAsync<LatticeException>(() => node.Set("Piece").DeleteAsync(2L).AsTask());
        Assert.Same(failure, veto);
        Assert.Equal(before, node.Position);
        Assert.Equal(id, failure.OperationId);
    }

    [Fact]
    public async Task A_join_observes_cancellation_even_when_notification_lags_publication()
    {
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var node = await OpenAsync(new ControlledTime(), value => id = value, storage);
        using var pause = new ViewerPause();
        using var cancel = new CancellationTokenSource();
        var items = node.Set("Piece");
        var first = items.DeleteAsync(1L).AsTask();
        try
        {
            await storage.NextAsync();
            var repeat = items.DeleteAsync(1L, LatticeSession.ForRetry(id), cancel.Token).AsTask();
            Assert.False(repeat.IsCompleted);
            using var registration = cancel.Token.Register(pause.Hold);
            var withdrawing = cancel.CancelAsync();
            try
            {
                await pause.EnteredAsync(withdrawing);
                Assert.True(cancel.IsCancellationRequested);
                storage.ReleaseAll();
                var result = await first.WaitAsync(Bound);
                Assert.Equal(result, (await node.GetOperationStatusAsync(id)).Result);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repeat.WaitAsync(Bound));
            }
            finally
            {
                pause.Release();
                await withdrawing.WaitAsync(Bound);
            }
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(TimeSpan.TicksPerSecond)]
    public async Task Neither_timer_rounding_nor_an_early_notification_expires_a_join(long ticks)
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var node = await OpenAsync(time, value => id = value, storage, timeout: TimeSpan.FromTicks(ticks));
        try
        {
            var items = node.Set("Piece");
            var original = items.DeleteAsync(1L).AsTask();
            await storage.NextAsync();
            var duplicate = items.DeleteAsync(1L, LatticeSession.ForRetry(id)).AsTask();
            Assert.False(duplicate.IsCompleted);
            var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            time.OnNextTimer(armed.SetResult);
            time.QueueNotification()();
            await Task.WhenAny(armed.Task, duplicate).WaitAsync(Bound);
            Assert.False(duplicate.IsCompleted);
            storage.ReleaseAll();
            Assert.Equal(await original.WaitAsync(Bound), await duplicate.WaitAsync(Bound));
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task Joining_a_large_update_drops_or_charges_the_private_operands_until_publication()
    {
        const int length = 200_000;
        var storage = new HeldPersistence(holding: false);
        LatticeOperationId id = default;
        await using var node = await OpenAsync(new ControlledTime(), value => id = value, storage);
        var items = node.Set("Piece");
        await node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        storage.Hold();
        try
        {
            var initial = items.CreateUpdate(1L);
            initial.Assign("Data", new byte[length]);
            var original = initial.CommitAsync().AsTask();
            await storage.NextAsync();
            var before = node.InspectHeld().Charged;
            var copies = Enumerable.Range(0, 100).Select(_ => Send(items, id)).ToArray();
            Assert.All(copies, copy => Assert.False(copy.Request.IsCompleted));
            GC.Collect();
            var alive = copies.Count(copy => copy.Owned.IsAlive);
            var delta = node.InspectHeld().Charged - before;
            storage.ReleaseAll();
            var result = await original.WaitAsync(Bound);
            foreach (var copy in copies)
            {
                Assert.Equal(result, await copy.Request.WaitAsync(Bound));
            }

            Assert.True(alive * length <= delta, $"Retained {alive} private binary payloads of {length} bytes, charged {delta}.");
        }
        finally
        {
            storage.ReleaseAll();
        }

        static (WeakReference Owned, Task<LatticeWriteResult> Request) Send(ILatticeSet items, LatticeOperationId id)
        {
            var update = items.CreateUpdate(1L);
            update.Assign("Data", new byte[length]);
            var weak = new WeakReference(update.ValidateContent().Commands[0].First);
            return (weak, update.CommitAsync(LatticeSession.ForRetry(id)).AsTask());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unsuccessful_growth_releases_every_partial_reservation(bool failDirectory)
    {
        // Refuse the page itself, then allow both page and buckets but
        // leave no space to replace the one-element page directory.
        var room = failDirectory
            ? MemoryBudget.ArrayBytes<OperationReceipt>(128) + MemoryBudget.ArrayBytes<int>(256)
            : 2048;
        var time = new ControlledTime();
        await using var node = await OpenAsync(time);
        var items = node.Set("Piece");
        var old = await items.DeleteAsync(4L);
        var start = node.InspectHeld().Charged;
        using (LeaveAbout(node, room, out _))
        using (var cancellation = new CancellationTokenSource())
        {
            var full = node.InspectHeld().Charged;
            var pending = items.DeleteAsync(2L, cancellation.Token).AsTask();
            for (var call = 0; call < 4096 && pending.IsCompleted; call++)
            {
                await pending;
                pending = items.DeleteAsync(2L, cancellation.Token).AsTask();
            }

            Assert.False(pending.IsCompleted);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));
            Assert.Equal(full, node.InspectHeld().Charged);
        }

        time.Advance(TimeSpan.FromMinutes(21));
        Assert.True(node.TryRunMaintenanceTurn());
        await ExpectExpiredAsync(node, old.OperationId, 4L);
        Assert.Equal(start, node.InspectHeld().Charged);
    }

    [Fact]
    public async Task Reclaiming_an_old_burst_preserves_dispatched_and_prepared_operations()
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence(holding: false);
        await using var node = await OpenAsync(time, storage: storage);
        var items = node.Set("Piece");
        var baseline = node.InspectHeld().Charged;
        for (var call = 0; call < 512; call++)
        {
            await items.DeleteAsync(1L);
        }

        time.Advance(TimeSpan.FromMinutes(14));
        storage.Hold();
        try
        {
            var dispatched = items.DeleteAsync(2L).AsTask();
            await storage.NextAsync();
            var prepared = items.DeleteAsync(3L).AsTask();
            Assert.Equal(2, node.Counters.QueuedWrites);
            time.Advance(TimeSpan.FromMinutes(2));
            for (var turn = 0; turn < 20; turn++)
            {
                Assert.True(node.TryRunMaintenanceTurn());
            }

            storage.ReleaseAll();
            var first = await dispatched.WaitAsync(Bound);
            var second = await prepared.WaitAsync(Bound);
            Assert.Equal(first, (await node.GetOperationStatusAsync(first.OperationId)).Result);
            Assert.Equal(second, (await node.GetOperationStatusAsync(second.OperationId)).Result);
            Assert.Equal(first, await items.DeleteAsync(2L, LatticeSession.ForRetry(first.OperationId)));
            Assert.Equal(second, await items.DeleteAsync(3L, LatticeSession.ForRetry(second.OperationId)));
            Assert.Equal(second.Position, node.Position);
            Assert.Equal(baseline, node.InspectHeld().Charged);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task Expiring_a_burst_releases_its_pages_while_a_later_result_stays_available()
    {
        var time = new ControlledTime();
        await using var node = await OpenAsync(time);
        var items = node.Set("Piece");
        var baseline = node.InspectHeld().Charged;
        for (var call = 0; call < 4096; call++)
        {
            await items.DeleteAsync(1L);
        }

        Assert.True(node.InspectHeld().Charged > baseline);
        time.Advance(TimeSpan.FromMinutes(14));
        var last = await items.DeleteAsync(1L);
        time.Advance(TimeSpan.FromMinutes(2));
        for (var turn = 0; turn < 100; turn++)
        {
            Assert.True(node.TryRunMaintenanceTurn());
        }

        Assert.Equal(last, (await node.GetOperationStatusAsync(last.OperationId)).Result);
        Assert.Equal(last, await items.DeleteAsync(1L, LatticeSession.ForRetry(last.OperationId)));
        Assert.Equal(baseline, node.InspectHeld().Charged);
    }
}
