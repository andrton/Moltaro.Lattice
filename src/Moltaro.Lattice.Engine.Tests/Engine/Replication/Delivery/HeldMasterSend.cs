using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// Stall one outbound send, after a whole previous frame when requested. A reset
// must interrupt it. The gate can also keep the cancelled sender on its stack
// while the test checks what that sender still holds.
internal sealed class HeldMasterSend(FrameKindEnum kind, Action? beforeFirstFrame = null) : IDisposable
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _matches;

    public Task EnteredAsync() => _entered.Task.WaitAsync(Bound);

    public Task CancelledAsync() => _cancelled.Task.WaitAsync(Bound);

    public bool Interrupted => _cancelled.Task.IsCompleted;

    public async ValueTask WaitAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (!WireFrame.TryTake(bytes.Span, out var frame) || frame.Kind != kind)
        {
            return;
        }

        var number = Interlocked.Increment(ref _matches);
        if (number == 1 && beforeFirstFrame is not null)
        {
            beforeFirstFrame();
            return;
        }

        if (number != (beforeFirstFrame is null ? 1 : 2))
        {
            return;
        }

        _entered.TrySetResult();
        using var registration = token.Register(() => _cancelled.TrySetResult());
        await _release.Task.WaitAsync(Bound);
        token.ThrowIfCancellationRequested();
    }

    public void Dispose() => _release.TrySetResult();
}
