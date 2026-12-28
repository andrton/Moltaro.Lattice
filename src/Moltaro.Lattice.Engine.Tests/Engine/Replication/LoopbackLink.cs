using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Replication.ConnectionEnds;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// A link on the loopback interface between one child and its master, for the tests that stand between
// the two as the network does: the child is given Address as its MasterUri, the link accepts its
// connection, connects to the master and runs two copies, one each way. The copy from the master to the
// child is the one a test gives (HeldLink holds or paces it, the frame relay of the tests of the
// protocol reads it frame by frame); the copy from the child to the master is a plain one unless a test
// gives another. Cut ends both connections with a reset, as the network does when the process of a peer
// is gone. A child that ends its connection in order has closed, and the link ends its side toward the
// master in order as well; when a side ends otherwise, the link resets the other. The link passes one
// connection, resets every later one and keeps its port until it ends: a freed port can go to any
// listener, which a child retrying it would then reach. So a child behind it that loses its master stays
// without it. Every wait is bounded, and DisposeAsync ends everything the link runs. The output of a test
// says which error of a socket ended a copy, since the nodes report only that a connection was lost.
internal sealed class LoopbackLink : IAsyncDisposable
{
    // The receive buffer of each socket of a link and of a peer of the tests (Peer), fixed before the
    // socket connects. Left to the system, the buffer of a connection grows: Windows tunes its receive
    // window up to 16 MiB, Linux its buffer up to tcp_rmem; a buffer the application fixes is tuned on
    // neither. What a link that holds, or a peer that reads nothing, lets the other side hand to its
    // socket is then this buffer and the sender's send buffer, which the sender does not fix. Measured on
    // Windows: a peer that reads nothing holds 65,536 bytes of a transaction of 16 MiB with this buffer,
    // and the master's socket about 128 KiB more; with a buffer of 64 MiB the peer holds the whole
    // transaction. Not measured on Linux, where a send buffer grows up to the largest size of tcp_wmem,
    // 4 MiB by default: there a write of the tests of 8 MiB is about twice what the two buffers can take,
    // so it still cannot fit, but by that margin and not by far.
    public const int ReceiveBuffer = 64 * 1024;

    // Guards the list of the sockets, which the copies, Cut and DisposeAsync reach from their threads.
    private readonly Lock _lock = new();

    private readonly List<Socket> _sockets = [];

    private readonly TcpListener _listener;

    private readonly IPEndPoint _master;

    private readonly Func<Socket, Socket, CancellationToken, Task> _toChild;

    private readonly Func<Socket, Socket, CancellationToken, Task> _toMaster;

    private readonly Action? _childEnded;

    private readonly CancellationTokenSource _ended = new();

    private readonly Task _run;

    // Started once the first connection is accepted; read after _run has ended.
    private Task _refusing = Task.CompletedTask;

    // Each copy reads from its first socket and writes to its second until the token ends or a socket
    // fails; an exception of a socket or of the token ends the copy and so the link. A link whose socket
    // the system refuses fails with the state of the system in the message (ListenFailure): when it
    // listens, at once; when it accepts the child, connects to the master or has no buffer for a copy, in
    // DisposeAsync, as a copy that fails otherwise does. childEnded is called when the child has ended its
    // connection in order, once the master has been told.
    public LoopbackLink(Uri masterUri, Func<Socket, Socket, CancellationToken, Task> toChild,
        Func<Socket, Socket, CancellationToken, Task>? toMaster = null, Action? childEnded = null)
    {
        _master = new IPEndPoint(IPAddress.Parse(masterUri.Host), masterUri.Port);
        _toChild = toChild;
        _toMaster = toMaster ?? CopyAsync;
        _childEnded = childEnded;

        try
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);

            // Set on the listening socket, so that the accepted one has it from its first segment.
            _listener.Server.ReceiveBufferSize = ReceiveBuffer;
            _listener.Start(1);
        }
        catch (SocketException exception)
        {
            throw new InvalidOperationException($"The link cannot listen on the loopback interface: {exception.Message} {ListenFailure.Describe(exception)}", exception);
        }

        Address = new Uri($"lattice://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
        _run = RunAsync();
    }

    // The address the child is given.
    public Uri Address { get; }

    // Copies until the sender ends its connection.
    public static async Task CopyAsync(Socket from, Socket to, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];

        while (true)
        {
            var read = await from.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);

            if (read == 0)
            {
                return;
            }

            await SendAsync(to, buffer.AsMemory(0, read), cancellationToken);
        }
    }

    // Sends all of the bytes.
    public static async Task SendAsync(Socket to, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        while (!bytes.IsEmpty)
        {
            var sent = await to.SendAsync(bytes, SocketFlags.None, cancellationToken);

            bytes = bytes[sent..];
        }
    }

    // Ends both connections with a reset.
    public void Cut()
    {
        Socket[] sockets;

        lock (_lock)
        {
            sockets = [.. _sockets];
        }

        foreach (var socket in sockets)
        {
            Reset(socket);
        }
    }

    // Ends the connection to the child in order, as a peer ends its sending side: the child reads the end
    // of the stream, without a reset, and the link passes nothing more to it. The connection to the master
    // stays until the child ends its own. Called once the child is connected, the first socket the link
    // tracks.
    public void EndToChildInOrder()
    {
        Socket child;

        lock (_lock)
        {
            child = _sockets[0];
        }

        child.Shutdown(SocketShutdown.Send);
    }

    // Completes once the child has ended its connection in order, or lost it, and the master has ended its own: the master then
    // holds nothing for a child that closed. A link that ends before that resets the connection to the master, which is
    // told that the child was lost and may come back.
    public Task ClosedAsync() => BoundedWait.ForAsync(_run, "The end of the connection of a child that closed");

    // Ends the link; a second call waits for the same end. The source of the token is not disposed, so
    // that a call after the first can still cancel it: it holds no timer and nothing to release.
    public async ValueTask DisposeAsync()
    {
        await _ended.CancelAsync();
        _listener.Stop();
        Cut();

        await BoundedWait.ForAsync(_run, "The end of the link");
        await BoundedWait.ForAsync(_refusing, "The end of the link");
    }

    private async Task RunAsync()
    {
        try
        {
            Socket child;
            Socket master;

            // A failure of a socket here, before the test ends the link, is not a peer that ended its
            // connection: the link was never set up.
            try
            {
                child = await _listener.AcceptSocketAsync(_ended.Token);

                Track(child);
                _refusing = RefuseLaterAsync();

                master = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = ReceiveBuffer };

                Track(master);
                await master.ConnectAsync(_master, _ended.Token);
            }
            // A test that ends the link during the setup still ends it: DisposeAsync cancels _ended before
            // it stops the listener and cuts the sockets, so their failures come after the cancellation.
            catch (SocketException exception) when (!_ended.IsCancellationRequested)
            {
                throw new InvalidOperationException($"The link cannot connect the child to its master at {_master}: {exception.Message} {ListenFailure.Describe(exception)}", exception);
            }

            var toMaster = RunCopyAsync("to the master", _toMaster, child, master);
            var toChild = RunCopyAsync("to the child", _toChild, master, child);

            // A child that has closed refuses what is still sent to it, which the link can see before the end of that child:
            // how the child ended is what the copy from it tells.
            if ((await Task.WhenAny(toMaster, toChild) == toMaster || !child.Connected) && await toMaster)
            {
                // What the master still sends goes on to the child, whose system refuses it once it has closed.
                master.Shutdown(SocketShutdown.Send);
                _childEnded?.Invoke();
                await toChild;
                await ReadToTheEndAsync(master, _ended.Token);
            }

            Cut();
            await Task.WhenAll(toMaster, toChild);
        }
        catch (Exception exception) when (EndsAConnection(exception))
        {
            // The test ended the link, or a peer ended its connection.
        }
        finally
        {
            Cut();
        }
    }

    // Drops what the master sends until it has ended its connection too: a reset could overtake the end in order it was told.
    private static async Task ReadToTheEndAsync(Socket master, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];

        while (await master.ReceiveAsync(buffer, SocketFlags.None, cancellationToken) > 0)
        {
        }
    }

    // Resets every connection after the first, until the link ends.
    private async Task RefuseLaterAsync()
    {
        while (!_ended.IsCancellationRequested)
        {
            try
            {
                Reset(await _listener.AcceptSocketAsync(_ended.Token));
            }
            catch (Exception exception) when (_ended.IsCancellationRequested || EndsAConnection(exception))
            {
                // The link ended (a listener stopped between the check and the accept throws
                // InvalidOperationException), or an attempt ended before it was accepted. A pause keeps a
                // failure that persists from spinning.
                if (!_ended.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10), CancellationToken.None);
                }
            }
        }
    }

    // True when the copy ended because its sender ended its connection in order.
    private async Task<bool> RunCopyAsync(string direction, Func<Socket, Socket, CancellationToken, Task> copy, Socket from, Socket to)
    {
        try
        {
            await copy(from, to, _ended.Token);
            return true;
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.NoBufferSpaceAvailable)
        {
            // The system ended the connection and no peer did, so nothing the nodes report after it is their doing.
            throw new InvalidOperationException($"The link cannot copy {direction}: {exception.Message} {ListenFailure.Describe(exception)}", exception);
        }
        catch (Exception exception) when (EndsAConnection(exception))
        {
            // The link was cut or ended, or a peer reset its connection.
            if (exception is SocketException failure)
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"The copy of the link {direction} ended with the socket error {failure.SocketErrorCode} (native {failure.NativeErrorCode}).");
            }

            return false;
        }
    }

    private void Track(Socket socket)
    {
        lock (_lock)
        {
            _sockets.Add(socket);
        }
    }
}
