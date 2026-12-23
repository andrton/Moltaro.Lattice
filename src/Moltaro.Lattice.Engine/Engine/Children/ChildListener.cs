using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Children;

// Where a master accepts its children: a task for each socket it listens at (ListenSockets), and one ChildConnection
// with a task of its own for every node that connects (docs/design/milestone-1-engine-contract.md, "The listener of a
// master"). It authenticates nobody. The lock protects the connections and whether the listener stops; no I/O and no
// await happens under it.
internal sealed class ChildListener
{
    // Between two attempts to accept at a socket that failed. A connection that comes meanwhile waits in the queue of
    // the system, which no application can tell from the network, so it is no option.
    private static readonly TimeSpan AcceptPause = TimeSpan.FromMilliseconds(100);

    private readonly Socket[] _sockets;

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

    private ChildListener(Socket[] sockets, Capture capture, ForwardedWrites writes, TimeSpan helloTimeout, int loadLimit, Uri address,
        EngineTestInputs? testInputs)
    {
        _sockets = sockets;
        _capture = capture;
        _writes = writes;
        _helloTimeout = helloTimeout;
        _testInputs = testInputs;
        Address = address;
        Turns = new LoadTurns(loadLimit, helloTimeout, capture.Tail.Time, writes.Budget, testInputs?.BeforeChildLoadReservation,
            testInputs?.BeforeForwardedPieceReservation);
    }

    // The host of ListenUri as it was given, with the port the sockets listen at.
    public Uri Address { get; }

    // The turns of the children to load.
    public LoadTurns Turns { get; }

    // Listens at the addresses the host of ListenUri names, and starts to accept. Fails as ListenSockets.Open does, with
    // nothing left open.
    public static ChildListener Start(Uri listenUri, IPAddress[] addresses, Capture capture, ForwardedWrites writes,
        TimeSpan helloTimeout, int loadLimit, EngineTestInputs? testInputs)
    {
        Socket[] sockets;

        if (testInputs?.Listener is { } bound)
        {
            bound.Listen();
            sockets = [bound];
        }
        else
        {
            sockets = ListenSockets.Open(listenUri, addresses, testInputs?.AfterFirstListenAddress);
        }

        try
        {
            var port = ((IPEndPoint)sockets[0].LocalEndPoint!).Port;
            var listener = new ChildListener(sockets, capture, writes, helloTimeout, loadLimit,
                new UriBuilder(listenUri.Scheme, listenUri.Host, port).Uri, testInputs);

            // Even a connection already waiting in the backlog must start outside the opening context.
            listener._accepting = Task.WhenAll(sockets.Select(socket => InstanceWorker.Start(() => listener.AcceptAsync(socket))));

            return listener;
        }
        catch
        {
            ListenSockets.Close(sockets);
            throw;
        }
    }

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
        ListenSockets.Close(_sockets);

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

    // Accepts at one of the sockets until the listener stops.
    private async Task AcceptAsync(Socket listening)
    {
        while (true)
        {
            Socket accepted;

            try
            {
                accepted = await listening.AcceptAsync(_closing.Token).ConfigureAwait(false);
            }
            catch (Exception) when (_closing.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException exception) when (exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
                // The peer left before it was accepted.
                continue;
            }
            catch (Exception)
            {
                // The system is out of sockets or buffers for a moment, for one.
                try
                {
                    await Task.Delay(AcceptPause, _closing.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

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
