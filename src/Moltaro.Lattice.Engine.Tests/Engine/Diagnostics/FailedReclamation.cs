using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Views;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Diagnostics.StatusChecks;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Diagnostics;

// Keep a view in the epoch after a real deletion. Reclamation may free a
// chunk of the deleted value, but close must still wait for the newer view.
internal sealed class FailedReclamation : IDisposable
{
    private readonly InvalidOperationException _cause = new("A reclamation step failed.");
    private readonly CountingNativeAllocator _allocator = new();
    private readonly HeldEngineCallback _waiting = new();
    private readonly HeldEngineCallback _notification = new();
    private readonly ViewerPause _view = new();
    private readonly TaskCompletionSource _waitingForView = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<(long Id, int Count)>? _reading;
    private long _retired;
    private int _attempts;
    private Lock? _writes;
    private bool _notifiedUnderLock;

    internal EngineTestInputs Inputs(HeldPersistence? storage = null, ControlledTime? time = null,
        Action<ReadOnlyMemory<byte>>? send = null, Action? pressure = null, Action? suspended = null) => new()
        {
            Allocator = _allocator,
            Persistence = storage,
            PositionWaitTime = time,
            BeforeChildSendAdmission = send,
            AfterChildApplicationSuspended = suspended,
            ObserveChildPressure = _ => pressure?.Invoke(),
            BeforeMaintenanceWait = _ => _waiting.Hold(),
            AfterMaintenanceMutation = () =>
            {
                Interlocked.Increment(ref _attempts);
                throw _cause;
            },
            BeforeFaultNotification = () =>
            {
                _notifiedUnderLock = _writes!.IsHeldByCurrentThread;
                _notification.Hold();
            },
            BeforeCloseReadWait = () => _waitingForView.TrySetResult(),
        };

    internal async Task PrepareAsync(EngineDatabase master, EngineDatabase node)
    {
        await _waiting.ReachedAsync();
        using var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(1, 8));
        batch.Insert(PieceSchema.Of(50, 8, data: 100_000));
        await batch.CommitAsync().AsTask().WaitAsync(Bound);
        var deletion = await master.Set<PieceSchema.Piece>().DeleteAsync(50L);
        await node.WaitForPositionAsync(deletion.Position, Bound).AsTask().WaitAsync(Bound);
        _retired = await MaintenanceStep.RunAfterAdmissionAsync(node, parts =>
        {
            node.Epochs.Advance();
            return parts.Arena.Counters.RetiredBytes;
        });
        Assert.True(_retired >= 100_000);
        _reading = InstanceBudget.HoldPieceView(node, _view);
        await _view.EnteredAsync(_reading);
    }

    internal async Task FaultAsync(EngineDatabase node, LatticeRoleEnum role)
    {
        var pieces = node.Set<PieceSchema.Piece>();
        var parts = node.Parts!;
        _writes = parts.Writes;
        var target = parts.Clock.At(parts.Clock.Sequence + 100);
        var waiter = node.WaitForPositionAsync(target, Bound).AsTask();
        Assert.False(waiter.IsCompleted);
        Assert.False(_waiting.HasContinued);
        _waiting.Release();
        await _notification.ReachedAsync();
        try
        {
            Assert.False(_notifiedUnderLock);
            Assert.Equal(LatticeDatabaseStateEnum.Faulted, node.State);
            var status = node.GetLocalStatus();
            Assert.Equal(LatticeDatabaseStateEnum.Faulted, status.State);
            Assert.Equal(LatticeStatusReasonEnum.Faulted, status.Reason);
            Assert.Equal(role == LatticeRoleEnum.Master ? LatticeConnectionStateEnum.NotApplicable : LatticeConnectionStateEnum.Disconnected,
                status.Connection);
            Assert.Equal(LatticeMaintenanceFailureEnum.IntegrityUncertain, status.MaintenanceFailure);
            NoProgress(status);
            Budget(node.Budget, status);
            Assert.InRange(parts.Arena.Counters.RetiredBytes, 1, _retired - 1);
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => pieces.Get(1L)).Error);
            await ExpectFailureAsync(pieces.InsertAsync(PieceSchema.Of(99, 8)).AsTask(), LatticeErrorEnum.Unavailable);
            Assert.False(node.TryRunMaintenanceTurn());
            Assert.False(_notification.HasContinued);
        }
        finally
        {
            _notification.Release();
        }

        await ExpectFailureAsync(waiter, LatticeErrorEnum.Unavailable);
    }

    internal async Task CloseAsync(EngineDatabase node, LatticeRoleEnum role)
    {
        var roots = node.Parts!.Roots;
        var count = roots.Count;
        var closing = node.CloseAsync().AsTask();
        await _waitingForView.Task.WaitAsync(Bound);
        Assert.False(closing.IsCompleted);
        Assert.True(_allocator.Outstanding > 0);
        Inactive(node, role, LatticeDatabaseStateEnum.Closed, LatticeMaintenanceFailureEnum.IntegrityUncertain);
        _view.Release();
        Assert.Equal((1L, 1), await _reading!.WaitAsync(Bound));
        Assert.Same(_cause, await Record.ExceptionAsync(() => closing.WaitAsync(Bound)));
        Assert.Same(_cause, await Record.ExceptionAsync(() => node.DisposeAsync().AsTask().WaitAsync(Bound)));
        _allocator.ExpectEverythingReturned();
        Assert.Equal(1, _attempts);

        // Count is a managed field. Completing the interrupted walk would release its deleted handle.
        Assert.Equal(count, roots.Count);
    }

    internal async Task FinishAsync(EngineDatabase node)
    {
        Dispose();
        _ = await Record.ExceptionAsync(() => node.CloseAsync().AsTask().WaitAsync(Bound));
    }

    public void Dispose()
    {
        _waiting.Dispose();
        _notification.Dispose();
        _view.Dispose();
    }
}
