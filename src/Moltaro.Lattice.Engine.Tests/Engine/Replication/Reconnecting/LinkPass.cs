using System.Net.Sockets;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Engine.Tests.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// One connection of a child to its master through a ReturningLink. It records every whole frame each side sent, in its
// order and before any change, and passes it. An end of either side is passed on as it came, in order or as a reset.
internal sealed class LinkPass(ReturningLink link, int number, Socket child, Socket master)
{
    // Guards the frames, which a test reads from its own thread.
    private readonly Lock _lock = new();

    private readonly List<WireFrame> _fromChild = [];

    private readonly List<WireFrame> _fromMaster = [];

    // Cancelled once the pass is over: ends a function of the test that holds a frame.
    private readonly CancellationTokenSource _over = new();

    private readonly TaskCompletionSource _childEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _masterEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _childLost;

    // From 1, in the order of the connections that reached a master.
    public int Number => number;

    public IReadOnlyList<WireFrame> FromChild
    {
        get
        {
            lock (_lock)
            {
                return [.. _fromChild];
            }
        }
    }

    public IReadOnlyList<WireFrame> FromMaster
    {
        get
        {
            lock (_lock)
            {
                return [.. _fromMaster];
            }
        }
    }

    // The child has closed or lost its side.
    public Task ChildEndedAsync() => BoundedWait.ForAsync(_childEnded.Task, "The end of the child's side of its connection");

    // The master has closed or lost its side.
    public Task MasterEndedAsync() => BoundedWait.ForAsync(_masterEnded.Task, "The end of the master's side of a connection of its child");

    // Both sides lose the connection by a reset.
    public void Cut()
    {
        _over.Cancel();
        Reset(child);
        Reset(master);
    }

    // The child alone loses it, as when the network fails in one direction: the master's side stands, and hears nothing.
    public void LoseChildSide()
    {
        Volatile.Write(ref _childLost, true);
        Reset(child);
    }

    public async Task RunAsync()
    {
        var toMaster = CopyAsync(child, master, _fromChild, () => link.FromChild, _childEnded);
        var toChild = CopyAsync(master, child, _fromMaster, () => link.FromMaster, _masterEnded);
        await Task.WhenAll(toMaster, toChild);
        Cut();
    }

    // A failure of a socket that is the end of its connection and not a defect of the test.
    public static bool EndsAConnection(Exception exception) =>
        exception is OperationCanceledException or SocketException or ObjectDisposedException;

    public static void Reset(Socket socket)
    {
        try
        {
            // A linger of zero makes the close a reset.
            socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception exception) when (EndsAConnection(exception))
        {
            // The socket has already ended.
        }

        socket.Dispose();
    }

    private async Task CopyAsync(Socket from, Socket to, List<WireFrame> frames,
        Func<Func<LinkPass, WireFrame, ValueTask<WireFrame?>>?> change, TaskCompletionSource ended)
    {
        var inOrder = false;
        try
        {
            await CopyFramesAsync(from, to, frames, change);
            inOrder = true;
        }
        catch (Exception exception) when (EndsAConnection(exception))
        {
            // The connection was cut, or a peer reset it.
        }
        finally
        {
            ended.TrySetResult();
        }

        if (from == child && Volatile.Read(ref _childLost))
        {
            return;
        }

        if (!inOrder)
        {
            Cut();
            return;
        }

        try
        {
            // Everything the sender gave has been passed: its end goes after it.
            to.Shutdown(SocketShutdown.Send);
        }
        catch (Exception exception) when (EndsAConnection(exception))
        {
            // The other side has ended too.
        }
    }

    private async Task CopyFramesAsync(Socket from, Socket to, List<WireFrame> frames,
        Func<Func<LinkPass, WireFrame, ValueTask<WireFrame?>>?> change)
    {
        var buffer = new byte[64 * 1024];
        var pending = new List<byte>();
        while (true)
        {
            var read = await from.ReceiveAsync(buffer, SocketFlags.None, _over.Token);
            if (read == 0)
            {
                return;
            }

            pending.AddRange(buffer.AsSpan(0, read));
            while (WireFrame.TryTake(CollectionsMarshal.AsSpan(pending), out var frame))
            {
                pending.RemoveRange(0, frame.Bytes.Length);
                lock (_lock)
                {
                    frames.Add(frame);
                }

                var passed = change() is { } function ? await function(this, frame).AsTask().WaitAsync(_over.Token) : frame;
                if (passed is not null && !(to == child && Volatile.Read(ref _childLost)))
                {
                    await PassAsync(to, passed);
                }
            }
        }
    }

    private async Task PassAsync(Socket to, WireFrame frame)
    {
        try
        {
            await LoopbackLink.SendAsync(to, frame.Bytes, _over.Token);
        }
        catch (Exception exception) when (EndsAConnection(exception) && to == child && Volatile.Read(ref _childLost))
        {
            // What the master still sends to a child that is gone reaches nobody.
        }
    }
}
