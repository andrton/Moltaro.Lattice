using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Children;

// Where a master accepts its children: a task for each socket it listens at (ListenSockets), and one ChildConnection
// with a task of its own for every node that connects (docs/design/milestone-1-engine-contract.md, "The listener of a
// master"). It authenticates nobody. One lock protects the connections and the stop; it is taken alone, and no I/O and no
// await happens under it.
internal sealed class ChildListener
{
    // Between two attempts to accept at a socket that failed. A connection that comes meanwhile waits in the queue of
    // the system, which no application can tell from the network, so it is no option.
    private static readonly TimeSpan AcceptPause = TimeSpan.FromMilliseconds(100);

    // Connections that say nothing leave one part in this many of the descriptors free, because the .NET runtime ends a
    // process that has none left: a storm of 40 s at a hard limit of 1,024 ended the process of the master in 19 of 21
    // runs without this reserve and in none of 20 with it.
    private const int ReservedPart = 4;

    private readonly Socket[] _sockets;

    // The first number of a descriptor in the reserve. A new descriptor gets the lowest free number, so number N means
    // that N others are open at least, whoever in the process opened them: a lower bound of their count, not the count.
    private readonly long _reserveStart;

    private readonly Capture _capture;

    private readonly ForwardedWrites _writes;

    private readonly TimeSpan _silenceTimeout;

    private readonly EngineTestInputs? _testInputs;

    private readonly CancellationTokenSource _closing = new();

    private readonly Lock _lock = new();

    // The connections that run, with their tasks; none is added once the listener stops. Each has a number in the order
    // in which they were accepted.
    private readonly Dictionary<ChildConnection, Task> _connections = [];
    private long _lastNumber;

    // The one stop, since when it runs and its task (StopAsync). Senders read the start under their own deadline gate,
    // without the lock of the listener.
    private long _graceStart;
    private volatile bool _stopping;
    private Task? _stopped;

    // Cancelled when no connection is to finish in order any more: each is reset.
    private readonly CancellationTokenSource _aborting = new();

    private Task _accepting = Task.CompletedTask;

    private ChildListener(Socket[] sockets, Capture capture, ForwardedWrites writes, TimeSpan openTimeout, int loadLimit, TimeSpan silenceTimeout,
        Uri address, EngineTestInputs? testInputs)
    {
        _sockets = sockets;
        _capture = capture;
        _writes = writes;
        _silenceTimeout = silenceTimeout;
        _testInputs = testInputs;
        Address = address;
        var limit = testInputs?.DescriptorLimit is { } given ? given() : DescriptorLimit.OfThisProcess();
        _reserveStart = limit is { } descriptors ? descriptors - descriptors / ReservedPart : long.MaxValue;
        Turns = new LoadTurns(loadLimit, openTimeout, capture.Tail.Time, writes.Budget, testInputs?.BeforeChildLoadReservation,
            testInputs?.BeforeForwardedPieceReservation);
    }

    // The host of ListenUri as it was given, with the port the sockets listen at.
    public Uri Address { get; }

    // The turns of the children to load.
    public LoadTurns Turns { get; }

    // Listens at the addresses the host of ListenUri names, and starts to accept. Fails as ListenSockets.Open does, with
    // nothing left open.
    public static ChildListener Start(Uri listenUri, IPAddress[] addresses, Capture capture, ForwardedWrites writes,
        TimeSpan openTimeout, int loadLimit, TimeSpan silenceTimeout, EngineTestInputs? testInputs)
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
            var listener = new ChildListener(sockets, capture, writes, openTimeout, loadLimit, silenceTimeout,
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

    // The one stop, which a fault or a close begins and every later call joins: one time for all connections, counted from
    // the first call. It runs on the pool, so that the thread that faults carries out nothing of a connection. abort, for a
    // fault after which the master cannot answer for its memory and for an open that failed, resets every connection at
    // once, also when they finish already.
    public Task StopAsync(bool abort = false)
    {
        if (abort)
        {
            _ = _aborting.CancelAsync();
        }

        lock (_lock)
        {
            if (_stopped is null)
            {
                _graceStart = _capture.Tail.Time.GetTimestamp();
                _stopping = true;
                _stopped = InstanceWorker.Start(EndAsync);

                // Nobody waits for the stop of a fault until the master closes.
                _stopped.ObserveFailure();
            }

            return _stopped;
        }
    }

    private async Task EndAsync()
    {
        Task[] running;
        ChildConnection[] connections;

        // After the mark of the stop, so that no connection is added later (Serve).
        lock (_lock)
        {
            running = [.. _connections.Values];
            connections = [.. _connections.Keys];
        }

        using var grace = new PeerDeadline(_capture.Tail.Time, _capture.Tail.PeerTimeout, ResetAll);
        ExceptionDispatchInfo? noGrace = null;
        if (connections.Length > 0)
        {
            try
            {
                grace.Start(_graceStart);
            }
            catch (Exception exception)
            {
                // Nothing would end the wait for a silent child, so none gets a time to finish.
                noGrace = ExceptionDispatchInfo.Capture(exception);
                _aborting.Cancel();
            }
        }

        // At once when the stop is an abort. A connection that was reset has nothing left to finish.
        using var aborted = _aborting.Token.UnsafeRegister(_ => ResetAll(), null);

        _closing.Cancel();
        var finishing = connections.Select(connection => connection.FinishAsync()).ToArray();

        // Closed under an accept that has just taken a connection, a socket of Windows can leave that connection open, and
        // its child waits for an answer until its OpenTimeout. An accept may wait for one of the connections ended above.
        await _accepting.ConfigureAwait(false);
        ListenSockets.Close(_sockets);

        await Task.WhenAll([.. finishing, .. running]).ConfigureAwait(false);

        // No child comes back to a master that has ended.
        lock (_capture.Tail.Writes)
        {
            _capture.Tail.DropClaims();
        }

        noGrace?.Throw();

        void ResetAll()
        {
            foreach (var connection in connections)
            {
                connection.Reset();
            }
        }
    }

    // Before a child is registered: ends its older connections, whose end the network may not have told yet, so that their
    // claim and their locks are free before the new one is decided on. False when a newer one has come and this one is out
    // of date. The end of a connection takes the lock of the writes, and so runs outside the lock of the listener.
    private bool EndOlder(ChildConnection connection, Guid instance)
    {
        ChildConnection[] others;
        lock (_lock)
        {
            connection.Instance = instance;
            others = [.. _connections.Keys.Where(other => other.Instance == instance && other != connection)];
        }

        foreach (var other in others)
        {
            if (other.Number > connection.Number)
            {
                return false;
            }

            other.Reset();
        }

        return true;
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

    // For the tests (EngineDatabase.UnderWay), in the same order of the locks.
    public void ReportActivity(EngineActivity activity)
    {
        lock (_lock)
        {
            activity.Connections = _connections.Count;
            foreach (var connection in _connections.Keys)
            {
                connection.ReportActivity(activity);
            }
        }
    }

    // Accepts at one of the sockets until the listener stops. After a connection whose descriptor lies in the reserve it
    // accepts no other until that very one has introduced itself or ended: waiting for any silent one would take a
    // descriptor more than was freed, each time. The close ends every connection, and with it this wait.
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

            var number = _testInputs?.DescriptorNumber?.Invoke(accepted) ?? accepted.Handle;

            if (Serve(accepted) is not { } introduced)
            {
                return;
            }

            if (number >= _reserveStart)
            {
                await introduced.ConfigureAwait(false);
            }
        }
    }

    // Starts a connection for the accepted socket and returns its ChildConnection.Introduced: null when the
    // listener stops, and the connection is reset. A socket whose connection cannot be set up, one the peer
    // has reset already for one, is disposed, and the listener goes on.
    private Task? Serve(Socket accepted)
    {
        ChildConnection connection;

        try
        {
            connection = new ChildConnection(accepted, Interlocked.Increment(ref _lastNumber), _capture, _writes, Turns, EndOlder, GraceExpired,
                _silenceTimeout, _testInputs);
        }
        catch (Exception)
        {
            accepted.Dispose();

            return Task.CompletedTask;
        }

        lock (_lock)
        {
            if (!_stopping)
            {
                // StopAsync finds every running connection. RunAsync yields before any connection work,
                // so nothing of the connection runs under the lock.
                _connections.Add(connection, RunAsync(connection));
                return connection.Introduced;
            }
        }

        connection.Reset();
        connection.ReleaseBacking();

        return null;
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
