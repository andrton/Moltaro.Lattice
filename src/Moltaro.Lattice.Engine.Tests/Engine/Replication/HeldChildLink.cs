using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// A link between one child and its master (LoopbackLink) that holds back what the child sends, as a
// network that stops taking the bytes of a sender would, for the tests of a write through a child that is
// in the middle of being sent. The child is given Address as its MasterUri; what the master sends passes
// at once. Until Hold the link passes everything the child sends; from then on it holds the first bytes
// it reads from the child, and everything after them, until Release, so that a send of the child that
// the fixed receive buffer of the link (LoopbackLink.ReceiveBuffer) and the send buffer of the child
// cannot take waits. An end in order of the master's side reaches the child in order, after everything
// the master sent, and resets no connection: a child whose master closes reads the frame Closed and the
// end, and its own side, with the sender on it, stays until the child ends it. It keeps every byte it
// read from the child, held or passed, so that a test can read the child's frames (WireFrame). Cut ends
// both connections with a reset, as the network does when the process of a peer is gone.
internal sealed class HeldChildLink : IAsyncDisposable
{
    // Guards the bytes the link read from the child, which a test reads from its own thread.
    private readonly Lock _lock = new();

    private readonly List<byte> _fromChild = [];

    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly LoopbackLink _link;

    private volatile bool _holding;

    private HeldChildLink(Uri masterUri)
    {
        _link = new LoopbackLink(masterUri, CopyToChildAsync, CopyToMasterAsync);
    }

    // The address the child is given.
    public Uri Address => _link.Address;

    // Every whole frame the child sent so far, those the link holds included.
    public IReadOnlyList<WireFrame> FromChild
    {
        get
        {
            lock (_lock)
            {
                return WireFrame.TakeAll([.. _fromChild]);
            }
        }
    }

    public static HeldChildLink Start(Uri masterUri) => new(masterUri);

    // A stopped reader still leaves room in the socket buffers. To expire a
    // write by timer alone, let the sender submit request bytes once and then
    // park it before its next admission can independently notice the deadline.
    public static Action<ReadOnlyMemory<byte>> HoldAfterFirstSend(HeldEngineCallback held)
    {
        var started = false;
        return bytes =>
        {
            if (started)
            {
                held.Hold();
            }
            else if (WireFrame.TryTake(bytes.Span, out var first) && first.Kind == FrameKindEnum.WriteRequest)
            {
                started = true;
            }
        };
    }

    // From now on the link holds what the child sends.
    public void Hold() => _holding = true;

    // Holds what the child sends from the moment the child has acknowledged its readiness position with
    // an Applied: a child acknowledges that position once it is ready, and an idle child sends nothing
    // after it until a write or, a third of PeerSilenceTimeout later, a Heartbeat.
    public async Task HoldOnceAcknowledgedAsync()
    {
        await Eventually.HoldsAsync(() => FromChild.Any(frame => frame.Kind == FrameKindEnum.Applied), "The child did not acknowledge its readiness position.");
        Hold();
    }

    // Completes once the link holds bytes it read from the child after Hold; fails when that has not
    // happened within the bound.
    public Task HeldAsync() => _held.Task.WaitAsync(Bound);

    // Passes what the link holds, and from now on everything.
    public void Release() => _released.TrySetResult();

    // Ends both connections with a reset.
    public void Cut() => _link.Cut();

    public ValueTask DisposeAsync() => _link.DisposeAsync();

    // Once the master has ended its side in order, the link ends its side toward the child in order as
    // well, and the copy waits until the link ends, so that the end of the master resets no connection.
    private static async Task CopyToChildAsync(Socket master, Socket child, CancellationToken cancellationToken)
    {
        await LoopbackLink.CopyAsync(master, child, cancellationToken);

        child.Shutdown(SocketShutdown.Send);
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private async Task CopyToMasterAsync(Socket child, Socket master, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];

        while (true)
        {
            var read = await child.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);

            if (read == 0)
            {
                return;
            }

            lock (_lock)
            {
                _fromChild.AddRange(buffer.AsSpan(0, read));
            }

            if (_holding && !_released.Task.IsCompleted)
            {
                _held.TrySetResult();
                await _released.Task.WaitAsync(cancellationToken);
            }

            await LoopbackLink.SendAsync(master, buffer.AsMemory(0, read), cancellationToken);
        }
    }
}
