using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child;

// How a child reaches the master at MasterUri and is accepted by it (docs/design/milestone-1-engine-contract.md, "Reaching
// the master"): at its open, attempt after attempt until OpenTimeout has passed (OpenAsync), and one attempt at a time once
// it has been Ready (ReturnAsync, from Following.FollowingLoop). It keeps nothing of an attempt.
internal sealed class MasterConnector(LatticeDatabaseOptions options, MemoryBudget budget, EngineTestInputs? inputs)
{
    // Validate has checked its form: lattice://host:port, with a port other than 0.
    private readonly Uri _address = options.MasterUri!;

    private readonly TimeSpan _openTimeout = options.OpenTimeout;

    private readonly TimeProvider _time = inputs?.DeliveryTime ?? TimeProvider.System;

    // The pauses between two attempts.
    public RetryPause Pauses() => new(options.ShortestReconnectPause, options.LongestReconnectPause);

    public Task PauseAsync(TimeSpan pause, CancellationToken cancellationToken) =>
        Task.Delay(PeerDeadline.TimerDelay(pause), _time, cancellationToken);

    // Unavailable when the master could not be reached within OpenTimeout, with the last failure of an attempt (LastFailure),
    // when it accepted the connection and replied nothing in what was left of that time, and when the two cannot go together;
    // InvalidConfiguration when it serves a database of another name; ValidationFailed for a reply that is not valid;
    // OperationCanceledException for the token.
    public async Task<MasterLink> OpenAsync(HelloBody hello, CancellationToken cancellationToken)
    {
        var patience = new Patience(_openTimeout, _time);
        var pause = Pauses();
        Exception? lastFailure = null;

        while (true)
        {
            if (patience.Left <= TimeSpan.Zero)
            {
                throw patience.Renewed ? NoTurn(lastFailure) : NotReached(lastFailure);
            }

            try
            {
                var answer = await AttemptAsync(hello, patience, cancellationToken).ConfigureAwait(false);

                return answer.Link ?? throw answer.Refusal!;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The time left to reach the master passed during the connect: the next round says so.
                continue;
            }
            catch (Exception exception) when (exception is SocketException or IOException)
            {
                // Not reached: refused, reset, or ended before the reply. Another attempt, after a pause.
                lastFailure = exception;
            }
            catch (TimeoutException exception)
            {
                throw patience.Renewed ? NoTurn(exception) : NotAccepted(exception);
            }

            var left = patience.Left;

            if (left > TimeSpan.Zero)
            {
                var next = pause.Next();

                await PauseAsync(next < left ? next : left, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // One attempt of a child that has been Ready, whose Hello says what it holds and has applied. It has OpenTimeout for
    // itself. Any exception says that no master gave a valid answer.
    public Task<MasterAnswer> ReturnAsync(HelloBody hello, CancellationToken cancellationToken) =>
        AttemptAsync(hello, new Patience(_openTimeout, _time), cancellationToken);

    // Connects, sends the Hello and waits for the answer, all within the time left. OperationCanceledException when it
    // passed during the connect, TimeoutException when it passed after it.
    private async Task<MasterAnswer> AttemptAsync(HelloBody hello, Patience patience, CancellationToken cancellationToken)
    {
        var socket = await ConnectAsync(patience, cancellationToken).ConfigureAwait(false);
        FrameConnection? connection = null;
        MasterLink? link = null;

        try
        {
            connection = new FrameConnection(socket, budget, inputs?.SocketReceive);
            connection.AddHello(FrameKindEnum.Hello, hello);
            await connection.SendAsync(cancellationToken).ConfigureAwait(false);

            var reply = await ReceiveAsync(connection, patience, cancellationToken).ConfigureAwait(false);

            // A turn freed for another child of a master that loads at most its limit at once.
            while (reply.Kind == FrameKindEnum.Waiting)
            {
                patience.Renew();
                reply = await ReceiveAsync(connection, patience, cancellationToken).ConfigureAwait(false);
            }

            if (RefusalOf(reply, hello, out var master) is { } refusal)
            {
                return refusal;
            }

            var end = hello.HoldsDatabase
                ? ReadReturn(await ReceiveAsync(connection, patience, cancellationToken).ConfigureAwait(false), hello)
                : default;

            link = new MasterLink(connection, master, _openTimeout, _time, budget, inputs?.BeforeChildSocketRead);

            return new MasterAnswer(link, end, null, LatticeStatusReasonEnum.None);
        }
        finally
        {
            if (link is null)
            {
                // The master may have taken back a child whose answer did not arrive in time: it keeps what the
                // child lacks only when the connection does not end in order. A child that closes needs nothing kept.
                if (hello.HoldsDatabase && !cancellationToken.IsCancellationRequested)
                {
                    connection?.Reset();
                }
                else
                {
                    connection?.Dispose();
                }

                connection?.ReleaseBacking();
                socket.Dispose();
            }
        }
    }

    // The connected socket of one attempt. A port the system refuses is asked for once more (RefusedPort).
    private async Task<Socket> ConnectAsync(Patience patience, CancellationToken cancellationToken)
    {
        // A deadline that ends early is read again by the next round of an open.
        using var timeLeft = new CancellationTokenSource(PeerDeadline.TimerDelay(patience.Left), _time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeLeft.Token);
        var endPoint = EndPointOf(_address);

        try
        {
            return await ConnectOnceAsync(endPoint, deadline.Token).ConfigureAwait(false);
        }
        catch (SocketException failure) when (RefusedPort.OfConnect(failure))
        {
            return await ConnectOnceAsync(endPoint, deadline.Token).ConfigureAwait(false);
        }
    }

    // The socket is the caller's once it is connected, and is disposed here when it does not connect.
    private static async Task<Socket> ConnectOnceAsync(EndPoint endPoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);

        try
        {
            await SocketAbort.AsCancellation(socket.ConnectAsync(endPoint, cancellationToken), cancellationToken).ConfigureAwait(false);

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Why the master refused the child, or the child refuses the master, null when the two go together: then the Hello of
    // the master is set. ValidationFailed for a frame that is no answer.
    private MasterAnswer? RefusalOf(in ReceivedFrame reply, in HelloBody child, out HelloBody master)
    {
        master = default;

        switch (reply.Kind)
        {
            case FrameKindEnum.Refuse:
                var reason = FrameCodec.ReadRefuseBody(new ReadOnlySequence<byte>(reply.Payload));

                return MasterAnswer.Refused(LatticeErrorEnum.Unavailable, $"The master at {_address} refused this child, for its {reason}.", StatusOf(reason));

            case FrameKindEnum.HelloReply:
                master = FrameCodec.ReadHelloBody(new ReadOnlySequence<byte>(reply.Payload));

                if (HelloCheck.RefusalOfMaster(child, master) is { } refusal)
                {
                    return MasterAnswer.Refused(LatticeErrorEnum.Unavailable, $"This child cannot load from the peer at {_address}: {refusal}",
                        LatticeStatusReasonEnum.MasterRefused);
                }

                // An open does not try again: the same master at that address answers the same.
                if (master.DatabaseName != child.DatabaseName)
                {
                    return MasterAnswer.Refused(LatticeErrorEnum.InvalidConfiguration,
                        $"The master at {_address} serves the database '{master.DatabaseName}', and this child is configured for '{child.DatabaseName}'. Check {nameof(LatticeDatabaseOptions.MasterUri)} and {nameof(LatticeDatabaseOptions.DatabaseName)} of this child.",
                        LatticeStatusReasonEnum.MasterRefused);
                }

                // Before anything of the load comes: the child reads what follows by its own schema.
                return child.SchemaFingerprint == default || child.SchemaFingerprint == master.SchemaFingerprint
                    ? null
                    : MasterAnswer.Refused(LatticeErrorEnum.Unavailable, $"The master at {_address} has another schema than this child.", LatticeStatusReasonEnum.SchemaChanged);

            default:
                throw new LatticeException(LatticeErrorEnum.ValidationFailed, $"The master at {_address} replied to the Hello with a {reply.Kind} frame.");
        }
    }

    // What the status of the child says of the refusal. A load mends the reasons not named here: the master serves this
    // database, or another one that took its place under the same name.
    private static LatticeStatusReasonEnum StatusOf(RefuseReasonEnum reason) => reason switch
    {
        RefuseReasonEnum.Format or RefuseReasonEnum.Role => LatticeStatusReasonEnum.MasterRefused,
        RefuseReasonEnum.Schema => LatticeStatusReasonEnum.SchemaChanged,
        _ => LatticeStatusReasonEnum.ReloadRequired,
    };

    // What a master that accepts a child without a load says after its HelloReply: a load of no root, from what the child
    // has applied.
    private static LoadEndBody ReadReturn(in ReceivedFrame frame, in HelloBody child)
    {
        if (frame.Kind != FrameKindEnum.LoadEnd)
        {
            throw Protocol.Invalid($"The master sent a {frame.Kind} frame to a child that comes back, where its position comes.");
        }

        var end = LoadEndBody.Read(frame.Payload.Span);

        return end.CaptureStart == child.Sequence && end.Roots == 0
            ? end
            : throw Protocol.Invalid($"The master goes on from the sequence {end.CaptureStart} after {end.Roots} roots, and this child has applied {child.Sequence}.");
    }

    // The next frame of the handshake within the time left; TimeoutException when it passes.
    private async Task<ReceivedFrame> ReceiveAsync(FrameConnection connection, Patience patience, CancellationToken cancellationToken)
    {
        var left = patience.Left;
        if (left <= TimeSpan.Zero)
        {
            throw new TimeoutException("The open timeout passed before the master replied.");
        }

        // Armed once, the deadline reads no clock when it ends, so on the system clock it may end up to a millisecond early.
        using var deadline = new CancellationTokenSource(PeerDeadline.TimerDelay(left), _time);
        using var waits = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        try
        {
            return await connection.ReceiveAsync(reading: null, waits.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No frame arrived from the master within {left}.");
        }
    }

    // The address of the master: an IP address, or a name that the system resolves when it connects.
    private static EndPoint EndPointOf(Uri address) =>
        IPAddress.TryParse(address.DnsSafeHost, out var host)
            ? new IPEndPoint(host, address.Port)
            : new DnsEndPoint(address.DnsSafeHost, address.Port);

    // Null: the time passed during the first connect, the lookup of its name included.
    private static string LastFailure(Exception? failure) => failure switch
    {
        null => "No attempt had failed by then: the connect, or the lookup of the name before it, was still waiting for an answer.",
        SocketException refused => $"The last attempt that failed ended with the socket error {refused.SocketErrorCode}.",
        _ => $"The last attempt that failed ended with: {failure.Message}",
    };

    private LatticeException NotReached(Exception? lastFailure) =>
        new(LatticeErrorEnum.Unavailable, $"The master at {_address} could not be reached within the open timeout of {_openTimeout}. {LastFailure(lastFailure)}", lastFailure);

    private LatticeException NotAccepted(Exception? innerException) =>
        new(LatticeErrorEnum.Unavailable, $"The master at {_address} did not accept this child within the open timeout of {_openTimeout}: it replied nothing to the Hello.", innerException);

    private LatticeException NoTurn(Exception? innerException)
    {
        // With a TimeoutException the child still stood in the line when the time was up: no failure ended its wait.
        var why = innerException is TimeoutException ? "" : $" {LastFailure(innerException)}";

        return new LatticeException(LatticeErrorEnum.Unavailable, $"The master at {_address} gave this child no turn to load within the open timeout of {_openTimeout} after the last turn that freed: it loads at most {nameof(LatticeDatabaseOptions.ConcurrentChildLoadLimit)} children at once. Raise OpenTimeout on this child and on the master, or that limit on the master; the replication guide, \"Delivery settings on the master\", says what each costs.{why}", innerException);
    }

    // The time in which the master has to answer: OpenTimeout, which every Waiting frame starts again.
    private sealed class Patience(TimeSpan timeout, TimeProvider time)
    {
        private long _started = time.GetTimestamp();

        public bool Renewed { get; private set; }

        public TimeSpan Left => timeout - time.GetElapsedTime(_started);

        public void Renew()
        {
            _started = time.GetTimestamp();
            Renewed = true;
        }
    }
}
