using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// A link between one child and its master that passes the frames the test lets through and holds the others
// (FrameRelay), so that a test sends them to the child itself, in parts and at moments of its choosing. The child is
// given Address as its MasterUri and ObserveRead as its EngineTestInputs.BeforeChildSocketRead, which it calls once
// any timer of that wait is armed: a clock the test moves after WaitingAsync or SendAsync moves within that wait. A
// part the child takes in more than one read can let the clock move while it still reads, which only gives it time.
internal sealed class HeldFrames : IAsyncDisposable
{
    private readonly TaskCompletionSource<Socket> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Released at each socket read the child begins. Not disposed: it holds no handle of the system.
    private readonly SemaphoreSlim _reads = new(0);

    private readonly LoopbackLink _link;

    private HeldFrames(Uri masterUri, Func<WireFrame, bool> passes)
    {
        Relay = FrameRelay.Start(masterUri, frame => passes(frame) ? [frame] : []);
        _link = new LoopbackLink(Relay.Address, (from, to, token) =>
        {
            to.NoDelay = true;
            _connected.TrySetResult(to);
            return LoopbackLink.CopyAsync(from, to, token);
        });
    }

    public Uri Address => _link.Address;

    // What the master sent, the frames held included.
    public FrameRelay Relay { get; }

    public static HeldFrames Start(Uri masterUri, Func<WireFrame, bool> passes) => new(masterUri, passes);

    public void ObserveRead() => _reads.Release();

    // Completes once the child begins a socket read not yet observed.
    public async Task WaitingAsync()
    {
        if (!await _reads.WaitAsync(Bound))
        {
            throw NoRead();
        }
    }

    // Sends the part and completes once the child begins its next socket read, or once the task given has ended: the
    // open, or the following of a ready child.
    public async Task SendAsync(ReadOnlyMemory<byte> part, Task ended)
    {
        while (_reads.Wait(0))
        {
        }

        await SendAsync(part);

        // A wait that the end of the task given makes needless is stopped, so that it takes no later read.
        using var stop = new CancellationTokenSource();
        var reading = _reads.WaitAsync(Bound, stop.Token);
        if (await Task.WhenAny(reading, ended) != reading)
        {
            await stop.CancelAsync();
            return;
        }

        if (!await reading)
        {
            throw NoRead();
        }
    }

    // Sends the part to the child and completes once it is sent, whatever the child does with it.
    public async Task SendAsync(ReadOnlyMemory<byte> part)
    {
        var child = await _connected.Task.WaitAsync(Bound);
        using var deadline = new CancellationTokenSource(Bound);
        await LoopbackLink.SendAsync(child, part, deadline.Token);
    }

    // Ends the connection of the child: by a reset, or in order (LoopbackLink).
    public void End(bool inOrder)
    {
        if (inOrder)
        {
            _link.EndToChildInOrder();
        }
        else
        {
            _link.Cut();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _link.DisposeAsync();
        await Relay.DisposeAsync();
    }

    private static TimeoutException NoRead() => new("The child began no socket read within the bound.");
}
