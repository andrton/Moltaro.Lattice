using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// Holds the send of each HelloReply of a master once Hold is called, until the test lets one through
// (PassOne) or all (Dispose): a connection whose turn has come holds its turn there, before its load, for
// as long as the test needs. Given to the master as EngineTestInputs.BeforeMasterSend. A reset of the
// connection ends its hold, as it ends any send.
internal sealed class HeldReplies : IDisposable
{
    private readonly SemaphoreSlim _passes = new(0);

    private volatile bool _holding;

    private int _entered;

    // The HelloReply sends that have reached the hold so far.
    public int Entered => Volatile.Read(ref _entered);

    public void Hold() => _holding = true;

    public async ValueTask WaitAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        if (!_holding || !WireFrame.TryTake(bytes.Span, out var frame) || frame.Kind != FrameKindEnum.HelloReply)
        {
            return;
        }

        Interlocked.Increment(ref _entered);
        await _passes.WaitAsync(Bound, cancellationToken);
    }

    // Completes once the given number of HelloReply sends have reached the hold.
    public Task EnteredAsync(int count) =>
        Eventually.HoldsAsync(() => Entered >= count, $"{count} HelloReply sends did not reach the hold.");

    public void PassOne() => _passes.Release();

    public void Dispose()
    {
        _holding = false;
        _passes.Release(1000);
    }
}
