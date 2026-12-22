using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// A link between one child and its master that passes the handshake and holds every later frame of the master
// (FrameRelay), so that a test sends the load to the child itself, in parts of its choosing. The child is given
// Address as its MasterUri and ObserveRead as its EngineTestInputs.BeforeChildSocketRead. After a part, SendAsync
// waits until the child begins to wait for bytes again, so that a clock the test moves then moves within that wait;
// a part the child takes in more than one read can let the clock move while it still reads, which only gives it time.
internal sealed class HeldLoad : IAsyncDisposable
{
    private readonly TaskCompletionSource<Socket> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Released at each wait of the child for bytes. Not disposed: it holds no handle of the system.
    private readonly SemaphoreSlim _waits = new(0);

    private readonly FrameRelay _relay;

    private readonly LoopbackLink _link;

    private HeldLoad(Uri masterUri)
    {
        _relay = FrameRelay.Start(masterUri, frame => frame.Kind == FrameKindEnum.HelloReply ? [frame] : []);
        _link = new LoopbackLink(_relay.Address, (from, to, token) =>
        {
            to.NoDelay = true;
            _connected.TrySetResult(to);
            return LoopbackLink.CopyAsync(from, to, token);
        });
    }

    public Uri Address => _link.Address;

    public static HeldLoad Start(Uri masterUri) => new(masterUri);

    public void ObserveRead() => _waits.Release();

    // Every frame the master sent after its HelloReply, up to its LoadEnd, as the bytes the child is to read.
    public async Task<byte[]> LoadAsync()
    {
        await Eventually.HoldsAsync(() => _relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.LoadEnd),
            "The master did not send the load.");
        var load = new List<byte>();
        foreach (var frame in _relay.FromMaster.SkipWhile(frame => frame.Kind != FrameKindEnum.HelloReply).Skip(1))
        {
            load.AddRange(frame.Bytes);
            if (frame.Kind == FrameKindEnum.LoadEnd)
            {
                break;
            }
        }

        return [.. load];
    }

    // Completes once the child, past its handshake, waits for the first bytes of its load.
    public Task LoadingAsync() => _waits.WaitAsync().WaitAsync(Bound);

    // Sends the part and completes once the child waits for bytes again, or once its open has ended.
    public async Task SendAsync(ReadOnlyMemory<byte> part, Task opening)
    {
        var child = await _connected.Task.WaitAsync(Bound);
        while (_waits.Wait(0))
        {
        }

        using var deadline = new CancellationTokenSource(Bound);
        await LoopbackLink.SendAsync(child, part, deadline.Token);
        await Task.WhenAny(_waits.WaitAsync(deadline.Token), opening).WaitAsync(Bound);
    }

    public async ValueTask DisposeAsync()
    {
        await _link.DisposeAsync();
        await _relay.DisposeAsync();
    }
}
