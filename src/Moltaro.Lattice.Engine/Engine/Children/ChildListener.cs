using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Children;

// Where a master accepts its children: a TCP socket listening at the address of ListenUri, and
// one ChildConnection for every node that connects, each run by a task of its own. The engine
// authenticates nobody: whoever reaches the address can load the whole database, so the address is
// reachable only from the nodes of the database, a precondition of deployment (milestone contract,
// "Replication transport and initial loading").
//
// The close is one operation and covers the network, so that a closed master leaves no child waiting for
// a reply: StopAsync runs once the barrier of the close has drained, so that every write admitted
// has ended with its reply recorded. It stops accepting and closes the listening socket, and tells every
// connection to finish (ChildConnection.Finish): a connection in its stream sends its child the replies it
// recorded, then what the tail holds for it, then the frame Closed, and ends its sending side in order;
// the child that reads marks itself without a master, ends every write it has no reply for in
// Unavailable, and ends its own side. The connections are waited for together, at most
// one SlowPeerTimeout; those still open then are reset. Its task completes only when the task that accepts
// and every task of a connection have ended. Then no task of the listener runs and its port is free.
//
// A fault that prevents the master from accounting for every outcome aborts all connections
// immediately. Otherwise the listener accepts until close. A failure that
// concerns one connection — the peer reset it before it was accepted, or setting it up failed — ends
// that connection, and the next one is accepted at once. Any other failure of the listening socket, such
// as the system running out of sockets or buffers for a moment, is tried again after a pause
// (Replication.RetryPause) that the close ends, so that a failure that lasts does not keep a processor
// busy. The master stays Ready meanwhile; a child it cannot accept fails its open after its OpenTimeout,
// and nothing else reports it: the engine has no diagnostics of the listener yet.
//
// What the lock protects: the connections and whether the listener stops, which the task that accepts
// and StopAsync change from their threads. No I/O and no await happens under it: a connection is reset
// after the lock is released.
internal sealed class ChildListener
{
    private readonly Socket _socket;

    private readonly Capture _capture;

    private readonly ForwardedWrites _writes;

    private readonly TimeSpan _helloTimeout;

    private readonly EngineTestInputs? _testInputs;

    private readonly CancellationTokenSource _closing = new();

    private readonly Lock _lock = new();

    // The connections that run, with their tasks; none is added once the listener stops.
    private readonly Dictionary<ChildConnection, Task> _connections = [];

    // Publish one origin to every sender before the first Finish. Senders can
    // check it under their own deadline gate without taking the listener lock.
    private long _graceStart;
    private volatile bool _stopping;

    private Task _accepting = Task.CompletedTask;

    private ChildListener(Socket socket, Capture capture, ForwardedWrites writes, TimeSpan helloTimeout, int loadLimit, Uri address,
        EngineTestInputs? testInputs)
    {
        _socket = socket;
        _capture = capture;
        _writes = writes;
        _helloTimeout = helloTimeout;
        _testInputs = testInputs;
        Address = address;
        Turns = new LoadTurns(loadLimit, helloTimeout, capture.Tail.Time, writes.Budget, testInputs?.BeforeChildLoadReservation,
            testInputs?.BeforeForwardedPieceReservation);
    }

    // The address children are given: the host of ListenUri with the port the socket listens at.
    public Uri Address { get; }

    // The turns of the children to load.
    public LoadTurns Turns { get; }

    // Listens at the address and starts to accept. The host names the network interface: an IP address,
    // or a name that the system resolves, whose first address is taken. A failure to listen, a port in
    // use for one or a name that resolves to no address, is the SocketException the system reports, and
    // nothing is left open.
    public static ChildListener Start(Uri listenUri, IPAddress[]? resolved, Capture capture, ForwardedWrites writes,
        TimeSpan helloTimeout, int loadLimit, EngineTestInputs? testInputs)
    {
        var socket = testInputs?.Listener ?? Bind(listenUri, resolved);
        ChildListener listener;

        try
        {
            socket.Listen();

            var port = ((IPEndPoint)socket.LocalEndPoint!).Port;

            listener = new ChildListener(socket, capture, writes, helloTimeout, loadLimit,
                new UriBuilder(listenUri.Scheme, listenUri.Host, port).Uri, testInputs);

            // Even a connection already waiting in the backlog must start outside the opening context.
            listener._accepting = InstanceWorker.Start(listener.AcceptAsync);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return listener;
    }

    private static Socket Bind(Uri listenUri, IPAddress[]? resolved)
    {
        var host = listenUri.DnsSafeHost;
        var address = IPAddress.TryParse(host, out var literal) ? literal : FirstAddress(resolved ?? Dns.GetHostAddresses(host));
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

        try
        {
            socket.Bind(new IPEndPoint(address, listenUri.Port));
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return socket;
    }

    // The first address the system resolves the name to; a name it resolves to none is refused as one it
    // does not know.
    private static IPAddress FirstAddress(IPAddress[] addresses) =>
        addresses is [var first, ..] ? first : throw new SocketException((int)SocketError.HostNotFound);

    // Close stops the listener once admitted writes have ended. An integrity fault
    // can stop it earlier, by reset, because outstanding replies cannot be promised.
    public async Task StopAsync(bool abort = false)
    {
        Task[] running;
        ChildConnection[] connections;

        lock (_lock)
        {
            if (!_stopping)
            {
                _graceStart = _capture.Tail.Time.GetTimestamp();
                _stopping = true;
            }

            running = [_accepting, .. _connections.Values];
            connections = [.. _connections.Keys];
        }

        using var grace = abort ? null : new PeerDeadline(_capture.Tail.Time, _capture.Tail.PeerTimeout, () =>
        {
            foreach (var connection in connections)
            {
                connection.Reset();
            }
        });

        if (grace is not null && connections.Length > 0)
        {
            grace.Start(_graceStart);
        }

        _closing.Cancel();
        _socket.Dispose();

        foreach (var connection in connections)
        {
            if (abort)
            {
                connection.Reset();
            }
            else
            {
                connection.Finish();
            }
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private bool GraceExpired(long now) =>
        _stopping && _capture.Tail.Time.GetElapsedTime(_graceStart, now) >= _capture.Tail.PeerTimeout;

    // For the inspection of the tests (EngineDatabase.InspectHeld): the arrays each connection holds. It
    // takes the lock of the connections, which no thread holds while it takes the lock of the writes: a
    // connection begins its work only after it was added (RunAsync).
    public void ReportHeld(List<HeldArray> held)
    {
        lock (_lock)
        {
            foreach (var connection in _connections.Keys)
            {
                connection.ReportHeld(held);
            }
        }
    }

    // Accepts until the listener stops (see the class).
    private async Task AcceptAsync()
    {
        var pause = default(RetryPause);

        while (true)
        {
            Socket accepted;

            try
            {
                accepted = await _socket.AcceptAsync(_closing.Token).ConfigureAwait(false);
            }
            catch (Exception) when (_closing.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException exception) when (exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
                continue;
            }
            catch (Exception)
            {
                // A failure of the listening socket that is not the peer's: tried again after a pause.
                try
                {
                    await Task.Delay(pause.Next(), _closing.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            pause.Reset();

            if (!Serve(accepted))
            {
                return;
            }
        }
    }

    // Starts a connection for the accepted socket: false when the listener stops, and the connection is
    // reset. A socket whose connection cannot be set up, one the peer has reset already for one, is
    // disposed, and the listener goes on.
    private bool Serve(Socket accepted)
    {
        ChildConnection connection;

        try
        {
            connection = new ChildConnection(accepted, _capture, _writes, Turns, _helloTimeout, GraceExpired, _testInputs);
        }
        catch (Exception)
        {
            accepted.Dispose();

            return true;
        }

        bool keepsAccepting;
        lock (_lock)
        {
            keepsAccepting = !_stopping;
            if (keepsAccepting)
            {
                // StopAsync finds every running connection. RunAsync yields before any connection work,
                // so nothing of the connection runs under the lock.
                _connections.Add(connection, RunAsync(connection));
                return true;
            }
        }

        connection.Reset();
        connection.ReleaseBacking();

        return keepsAccepting;
    }

    // Runs one connection and forgets it when it has ended.
    private async Task RunAsync(ChildConnection connection)
    {
        await Task.Yield();
        await connection.RunAsync().ConfigureAwait(false);

        lock (_lock)
        {
            _connections.Remove(connection);
        }
    }
}
