using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;
using Moltaro.Lattice.Engine.Tests.Engine.Operations;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

public sealed class LockReleaseRaceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disposal_between_a_shutdown_mark_and_notification_preserves_the_loss_signal(bool fault)
    {
        using var marked = new HeldEngineCallback();
        var hooks = new EngineTestInputs
        {
            AfterCloseStatePublication = fault ? null : marked.Hold,
            BeforeFaultNotification = fault ? marked.Hold : null,
        };
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        }, hooks);

        await master.OpenAsync().AsTask().WaitAsync(Bound);
        var holder = await master.Locks.AcquireExclusiveAsync("ledger");
        var lost = holder.LockLostToken;
        var stop = Task.Run(() => fault ? MasterFault.FaultAsync(master, id: 1) : master.CloseAsync().AsTask());
        try
        {
            await marked.ReachedAsync(stop);
            await holder.DisposeAsync().AsTask().WaitAsync(Bound);
            Assert.False(marked.HasContinued);
        }
        finally
        {
            marked.Release();
            await stop.WaitAsync(Bound);
        }

        Assert.True(lost.IsCancellationRequested);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Settlement_rechecks_the_release_deadline_before_the_timer_is_delivered(int ticks)
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var master = await OperationMaster.OpenAsync(time, value => id = value, storage);
        try
        {
            var owner = await master.Locks.AcquireExclusiveAsync("ledger").AsTask().WaitAsync(Bound);
            var lost = owner.LockLostToken;
            var pieces = master.Set("Piece");
            var original = pieces.DeleteAsync(1L).AsTask();
            await storage.NextAsync();
            using var cancel = new CancellationTokenSource();
            var joined = pieces.DeleteAsync(1L, id, cancel.Token).AsTask();
            Assert.False(joined.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joined.WaitAsync(Bound));

            var releasing = owner.DisposeAsync().AsTask();
            Assert.False(releasing.IsCompleted);
            time.Advance(new LatticeDatabaseOptions().SlowPeerTimeout + TimeSpan.FromTicks(ticks));
            storage.ReleaseAll();
            await original.WaitAsync(Bound);
            await releasing.WaitAsync(Bound);
            Assert.Equal(ticks >= 0, lost.IsCancellationRequested);
            // A disposal that has lost its grant ends before the lock is free: the next request may wait for a moment.
            await using var next = ticks < 0
                ? await master.Locks.TryAcquireExclusiveAsync("ledger")
                : await master.Locks.AcquireExclusiveAsync("ledger").AsTask().WaitAsync(Bound);
            Assert.NotNull(next);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }
}
