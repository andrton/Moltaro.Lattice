using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Replication;

// One connection of the replication transport over a connected TCP socket, which it owns: the frames a
// node sends and receives, whole (FrameCodec), numbered in their order on each side (milestone contract,
// "Replication transport and initial loading"; its buffers, docs/design/storage-and-maintenance.md, "The
// memory budget"). One task at a time uses each side, and the two may run at once; Dispose and Reset may
// come from any thread, and the calls in progress then fail. No lock is held across I/O.
internal sealed class FrameConnection : IDisposable
{
    // The bytes of the full buffers: the received bytes and the frames to send.
    public static readonly long FullBufferBytes =
        MemoryBudget.ArrayBytes<byte>(2 * Protocol.MaxFrame) + MemoryBudget.ArrayBytes<byte>(Protocol.AppliedAndMaxFrame);

    // The largest frame of the handshake before the turn of a child: a Hello, or a reply without leaderships. Waiting and
    // Refuse are smaller.
    private const int HandshakeFrame = Protocol.HeaderSize + Protocol.HelloPayloadSize + Protocol.CheckSize;

    private readonly Socket _socket;

    private readonly MemoryBudget _budget;

    // For a master: the deadline of each pending send, its SlowPeerTimeout, and the check of its delivery
    // claim before each socket send (milestone contract, "A connection on the master").
    private readonly PeerDeadline? _sendDeadline;

    private readonly Action? _checkDelivery;

    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? _beforeMasterSend;

    // For the tests of the engine: a receive in place of that of the socket (EngineTestInputs.SocketReceive).
    private readonly Func<Socket, Memory<byte>, CancellationToken, ValueTask<int>>? _receive;

    // For a master: the pause of its reading from the child, which counts how long its sends wait for it.
    private readonly ReadingPause? _pause;

    // Received bytes: the unread ones lie from _start to _end. The full buffer holds two of the largest
    // frames: a frame is used before the next is received, so one frame and the start of the next always
    // fit, and the payload a receive returns lies here until the next ReceiveAsync; ReceiveAheadAsync leaves it
    // in place.
    private byte[] _received;

    // For the tests of the engine: the array the bytes are received into.
    internal byte[] ReceiveArray => _received;

    private int _start;

    private int _end;

    // The frames added and not sent yet. The full buffer holds an Applied and the largest frame
    // (Protocol.AppliedAndMaxFrame), which a child's sender adds before one send, and never grows: a caller
    // that adds several frames asks Fits before each and sends what waits, so a full budget never refuses a
    // frame of a live connection.
    private FixedByteWriter _outgoing;

    // Whether the buffers are the full ones, which the budget charges.
    private bool _full;

    // The stream sequence of the last frame added, and of the next frame expected. The transport is ordered,
    // so a frame received out of order is a defect of the sender, refused as one whose check fails.
    private ulong _added;

    private ulong _expected = 1;

    // A connection of a child: takes the socket, which is connected, and its full buffers at once.
    // BudgetRefusedException when the budget cannot hold them.
    public FrameConnection(Socket socket, MemoryBudget budget, Func<Socket, Memory<byte>, CancellationToken, ValueTask<int>>? receive = null)
        : this(socket, budget, sendDeadline: null, beforeMasterSend: null, checkDelivery: null, receive: receive)
    {
        budget.Reserve(FullBufferBytes);

        try
        {
            TakeFullBuffers();
        }
        catch
        {
            budget.Release(FullBufferBytes);
            throw;
        }
    }

    // A connection a master accepted: takes the socket, which is connected, with the buffers of the
    // handshake until the turn of its child (TakeFullBuffers). The frames of the transport are written whole
    // and the handshake waits for the reply to a small frame, so the socket sends at once, without the delay
    // that holds back a small segment.
    public FrameConnection(Socket socket, MemoryBudget budget, PeerDeadline? sendDeadline,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? beforeMasterSend, Action? checkDelivery,
        ReadingPause? pause = null, Func<Socket, Memory<byte>, CancellationToken, ValueTask<int>>? receive = null)
    {
        _sendDeadline = sendDeadline;
        _beforeMasterSend = beforeMasterSend;
        _checkDelivery = checkDelivery;
        _pause = pause;
        _receive = receive;
        _socket = socket;
        _socket.NoDelay = true;
        _budget = budget;
        _received = new byte[HandshakeFrame];
        _outgoing = new FixedByteWriter(HandshakeFrame);
    }

    // Replaces the buffers of the handshake by the full ones, with the bytes received and not
    // taken yet; no frame waits to be sent. The caller has reserved FullBufferBytes, and the connection holds
    // that charge from now on.
    public void TakeFullBuffers()
    {
        Debug.Assert(!_full && _outgoing.WrittenCount == 0, "The buffers of the handshake hold no frame to send.");

        var received = new byte[2 * Protocol.MaxFrame];
        var outgoing = new FixedByteWriter(Protocol.AppliedAndMaxFrame);

        _received.AsSpan(_start, _end - _start).CopyTo(received);
        _end -= _start;
        _start = 0;
        _received = received;
        _outgoing = outgoing;
        _full = true;
    }

    // Whether a frame of the payload length fits beside the frames waiting to be sent (_outgoing).
    public bool Fits(int payloadLength) =>
        _outgoing.WrittenCount + Protocol.HeaderSize + payloadLength + Protocol.CheckSize <= _outgoing.Capacity;

    // Writes a frame of the kind, with the flags and the payload, into the frames waiting to be sent; its
    // correlation id is 0, as in every frame of the load and of the stream. InvalidOperationException when
    // the frame does not fit (Fits), a defect of the caller; the frame then takes no stream sequence.
    public void Add(FrameKindEnum kind, uint flags, ReadOnlySpan<byte> payload) =>
        Add(kind, flags, correlationId: 0, payload);

    // The same, for a frame of a forwarded write or of its reply, with the id that pairs the two.
    public void Add(FrameKindEnum kind, uint flags, ulong correlationId, ReadOnlySpan<byte> payload)
    {
        FrameCodec.Write(_outgoing, kind, flags, correlationId, _added + 1, payload);
        _added++;
    }

    // The same, for a payload not held in one span (Forwarding.OutgoingMessage): the caller copies it in after the
    // header of the frame returned, then ends the frame with SealFrame.
    public Span<byte> OpenFrame(FrameKindEnum kind, uint flags, ulong correlationId, int payloadLength) =>
        FrameCodec.Open(_outgoing, kind, flags, correlationId, _added + 1, payloadLength);

    public void SealFrame(Span<byte> frame)
    {
        FrameCodec.Seal(_outgoing, frame);
        _added++;
    }

    // Writes a Hello or a HelloReply.
    public void AddHello(FrameKindEnum kind, in HelloBody hello)
    {
        var body = new ArrayBufferWriter<byte>(Protocol.HelloPayloadSize);

        FrameCodec.WriteHelloBody(body, hello);
        Add(kind, 0, body.WrittenSpan);
    }

    // Writes a Refuse with the reason.
    public void AddRefuse(RefuseReasonEnum reason)
    {
        var body = new ArrayBufferWriter<byte>(Protocol.RefusePayloadSize);

        FrameCodec.WriteRefuseBody(body, reason);
        Add(FrameKindEnum.Refuse, 0, body.WrittenSpan);
    }

    // Completes when the peer sends a byte or ends the connection, and takes nothing it sent. A receive of no bytes
    // is only a hint: on Linux it also completes with nothing to read, so the wait goes on until the socket can be
    // read, which a byte, the end or a reset makes it. The token ends the wait. One abort is passed over (ReceiveAsync).
    public async Task WaitForPeerAsync(CancellationToken cancellationToken)
    {
        var aborted = false;

        do
        {
            try
            {
                await ReceivePartAsync(Memory<byte>.Empty, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException failure) when (failure.SocketErrorCode == SocketError.OperationAborted && !aborted)
            {
                aborted = true;
            }
        }
        while (!_socket.Poll(0, SelectMode.SelectRead));
    }

    // While the reading pauses with the frame it took last not used yet: receives what the peer sends into the
    // room after the unread bytes, which stay where they are, as the next ReceiveAsync would. True once the peer
    // has ended the connection, false once the room is full; the token ends the wait, and a reset passes through.
    // One abort without a byte after it is passed over (ReceiveAsync).
    public async Task<bool> ReceiveAheadAsync(CancellationToken cancellationToken)
    {
        var aborted = false;

        while (_end < _received.Length)
        {
            int read;

            try
            {
                read = await ReceivePartAsync(_received.AsMemory(_end), cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException failure) when (failure.SocketErrorCode == SocketError.OperationAborted && !aborted)
            {
                aborted = true;

                continue;
            }

            if (read == 0)
            {
                return true;
            }

            _end += read;
            aborted = false;
        }

        return false;
    }

    // Whether a receive would return at once, as it does while bytes wait in the system, and at the end of the stream or
    // a reset. ObjectDisposedException once the connection has ended.
    public bool HoldsUnreceived => _socket.Poll(0, SelectMode.SelectRead);

    // For the tests of the engine: how many frames were added to be sent, and how many of the peer were taken.
    internal (ulong Added, ulong Taken) Passed => (Volatile.Read(ref _added), Volatile.Read(ref _expected));

    // For the tests of the engine: whether the deadline of the sends of a master rests (SuspendSendDeadline).
    internal bool SendDeadlineRests => _sendDeadline?.Rests == true;

    // The bytes of the frames added and not sent yet.
    public int PendingBytes => _outgoing.WrittenCount;

    // Whether a whole frame has been received and waits to be taken by the next ReceiveAsync, which then
    // returns it without waiting: a child acknowledges what it has applied when no more of the stream
    // waits (Engine.Child.Following.Follower). Whether the frame is valid is not looked at here.
    public bool HoldsFrame
    {
        get
        {
            var unread = _end - _start;

            return unread >= Protocol.HeaderSize
                && unread - Protocol.HeaderSize >= BinaryPrimitives.ReadUInt32LittleEndian(_received.AsSpan(_start + 12));
        }
    }

    // The following child admits each socket write separately. It is the only
    // producer and does not add another frame until it has sent this memory.
    public ReadOnlyMemory<byte> TakeOutgoing()
    {
        var bytes = _outgoing.WrittenMemory;
        _outgoing.ResetWrittenCount();
        return bytes;
    }

    public ValueTask<int> SendPartAsync(ReadOnlyMemory<byte> bytes,
        Func<Socket, ReadOnlyMemory<byte>, CancellationToken, ValueTask<int>>? send, CancellationToken cancellationToken) =>
        send is null
            ? SocketAbort.AsCancellation(_socket.SendAsync(bytes, SocketFlags.None, cancellationToken), cancellationToken)
            : send(_socket, bytes, cancellationToken);

    // Sends every frame added since the last send. A failure of the socket passes through as the
    // socket reports it; the token ends the wait with OperationCanceledException.
    public async ValueTask SendAsync(CancellationToken cancellationToken)
    {
        var unsent = _outgoing.WrittenMemory;

        if (!unsent.IsEmpty)
        {
            _sendDeadline?.Start();
        }

        while (!unsent.IsEmpty)
        {
            if (_beforeMasterSend is { } beforeSend)
            {
                await beforeSend(unsent, cancellationToken).ConfigureAwait(false);
            }

            _checkDelivery?.Invoke();
            _sendDeadline?.Admit();
            var sending = SocketAbort.AsCancellation(_socket.SendAsync(unsent, SocketFlags.None, cancellationToken), cancellationToken);

            // A send the socket does not take at once waits for the peer. One that fails ends the connection and its pause.
            var waits = !sending.IsCompleted;
            if (waits)
            {
                _pause?.BeginWait();
            }

            var sent = await sending.ConfigureAwait(false);
            if (waits)
            {
                _pause?.EndWait();
            }

            if (sent == 0 && _sendDeadline is not null)
            {
                throw new IOException("The child stopped receiving frames.");
            }

            unsent = unsent[sent..];
            _sendDeadline?.Progress(!unsent.IsEmpty);
        }

        _outgoing.ResetWrittenCount();
    }

    // For a master: the deadline of its sends does not count while its child, which has its load, is not Ready.
    public void SuspendSendDeadline() => _sendDeadline!.Suspend();

    public void ResumeSendDeadline() => _sendDeadline!.Resume();

    // Receives the next frame. With a reading, TimeoutException once the time of its wait is up (ReadProgress);
    // without one, it waits until the peer sends or ends the connection. IOException when the peer
    // ended the connection before a whole frame came; LatticeException with ValidationFailed for a frame that is not
    // valid (FrameCodec.TryRead) or out of its order; OperationCanceledException for the token, which is the token the
    // reading ends with; a failure of the socket as the socket reports it.
    public async ValueTask<ReceivedFrame> ReceiveAsync(ReadProgress? reading, CancellationToken cancellationToken)
    {
        if (TryTake(out var frame))
        {
            return frame;
        }

        // Whether this receive was aborted, and asked for once more, since the last byte. Windows can abort one of a healthy
        // connection although no token asked for it (docs/design/milestone-1-engine-contract.md, "Waiting").
        var aborted = false;

        try
        {
            while (true)
            {
                MakeRoom();

                if (_end == _received.Length)
                {
                    throw Protocol.Invalid("A frame larger than those of the handshake came before the connection took its full buffers.");
                }

                var token = reading is null ? cancellationToken : reading.Wait();
                int read;

                try
                {
                    read = await ReceivePartAsync(_received.AsMemory(_end), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (reading is not null && !cancellationToken.IsCancellationRequested)
                {
                    if (await reading.ReadsOnAsync(_socket).ConfigureAwait(false))
                    {
                        continue;
                    }

                    throw new TimeoutException("The peer did not send within the timeout.");
                }
                catch (SocketException failure) when (failure.SocketErrorCode == SocketError.OperationAborted && !aborted)
                {
                    // A token cancelled by now ends the second ask at once. The reading still waits, so its time goes on.
                    aborted = true;

                    continue;
                }

                if (read == 0)
                {
                    throw new IOException("The peer ended the connection.");
                }

                if (reading is not null)
                {
                    await reading.ArrivedAsync().ConfigureAwait(false);
                }

                _end += read;
                aborted = false;

                if (TryTake(out frame))
                {
                    return frame;
                }
            }
        }
        finally
        {
            reading?.Stop();
        }
    }

    // One receive of the socket. Not asynchronous itself, so that a receive that waits costs no state machine more.
    private ValueTask<int> ReceivePartAsync(Memory<byte> room, CancellationToken cancellationToken) =>
        SocketAbort.AsCancellation(
            _receive is null ? _socket.ReceiveAsync(room, SocketFlags.None, cancellationToken) : _receive(_socket, room, cancellationToken),
            cancellationToken);

    // After a receive that was cancelled: whether the end of the peer's stream has arrived. What stands before it is
    // dropped. A peer that has ended sends nothing more, so its end stands right behind the bytes that are here now.
    public bool PeerHasEnded()
    {
        try
        {
            var unread = _socket.Available;

            while (unread >= 0 && HoldsUnreceived)
            {
                var read = _socket.Receive(_received);
                if (read == 0)
                {
                    return true;
                }

                unread -= read;
            }
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // The connection was lost, or this side has ended it.
        }

        return false;
    }

    // Ends the connection by a reset, without the closing handshake of TCP, so that no end of the
    // connection waits on this side of it: what the close of a node does to its connections, so that its
    // port is free as soon as they are gone. Bytes not sent yet are dropped.
    public void Reset()
    {
        try
        {
            _socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // The socket has ended already.
        }

        _socket.Dispose();
    }

    // Ends the sending side in order: what was sent arrives, then the end of the stream, which the peer
    // reads as the end of the connection; this side goes on receiving until the peer ends its own (the
    // close of a master, Engine.Children.ChildConnection). A socket that has ended already is left as it
    // is.
    public void EndSending()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // The socket is not connected any more, or has ended already.
        }
    }

    // Ends the connection in order: what was sent arrives, then the end. Only the sending side is shut down: to
    // shut down the other one while bytes of the peer lie unread resets the connection, and the peer never reads the end.
    public void Dispose()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // The socket is not connected any more, or has ended already.
        }

        _socket.Dispose();
    }

    // Releases the two buffers, and their charge when they are the full ones. Socket shutdown can race with
    // the send and receive loops, so their owner calls this only once both loops are done with their memory;
    // a second call does nothing.
    public void ReleaseBacking()
    {
        var received = Interlocked.Exchange(ref _received, []);
        if (received.Length != 0)
        {
            _sendDeadline?.Dispose();

            if (_full)
            {
                _budget.Release(FullBufferBytes);
            }
        }
    }

    // Adds the buffer of the received bytes and that of the frames to send, until they are released; the
    // buffers of the handshake are reported too, though the budget does not charge them.
    public void ReportHeld(List<HeldArray> held)
    {
        var received = _received;
        var outgoing = _outgoing;

        if (received.Length != 0)
        {
            held.Add(new HeldArray(nameof(FrameConnection), typeof(byte), received.Length));
            held.Add(new HeldArray(nameof(FrameConnection), typeof(byte), outgoing.Capacity));
        }
    }

    // Takes the next whole frame from the received bytes, when they hold one.
    private bool TryTake(out ReceivedFrame frame)
    {
        var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(_received, _start, _end - _start));

        if (!FrameCodec.TryRead(ref reader, out var header, out var payload))
        {
            frame = default;

            return false;
        }

        if (header.StreamSequence != _expected)
        {
            throw new LatticeException(LatticeErrorEnum.ValidationFailed, $"A {header.Kind} frame has the stream sequence {header.StreamSequence}, where {_expected} comes next.");
        }

        _expected++;
        frame = new ReceivedFrame(header, _received.AsMemory(_start + Protocol.HeaderSize, (int)payload.Length));
        _start += (int)reader.Consumed;

        return true;
    }

    // Gives the next read room for a whole frame: what is unread, less than a frame since TryTake took
    // none, moves to the start of the buffer when the room after it is smaller than a frame.
    private void MakeRoom()
    {
        if (_start == _end)
        {
            _start = 0;
            _end = 0;

            return;
        }

        if (_received.Length - _end >= Protocol.MaxFrame)
        {
            return;
        }

        Buffer.BlockCopy(_received, _start, _received, 0, _end - _start);
        _end -= _start;
        _start = 0;
    }
}
