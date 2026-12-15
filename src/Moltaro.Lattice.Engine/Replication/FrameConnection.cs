using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Replication;

// One connection of the replication transport over a connected TCP socket: the frames a node sends and
// the frames it receives, whole (FrameCodec), numbered in their order on each side (milestone contract,
// "Replication transport and initial loading"). The connection owns its
// socket and closes it when it is disposed.
//
// Sending. Add writes a frame, with the next stream sequence of this side, into the buffer of the frames
// waiting to be sent, and SendAsync sends them all. The buffer has the capacity of an Applied and the
// largest frame (Protocol.AppliedAndMaxFrame), which a child's sender adds before one send, and it never
// grows (FixedByteWriter): a caller that adds several frames before a send asks Fits before each and sends
// what waits when the next one does not fit. A frame that does not fit is a defect of its caller, refused
// with InvalidOperationException, and nothing of it is added. So once the connection has its full buffers,
// a full budget never refuses a frame, and never ends a live connection (docs/design/storage-and-maintenance.md,
// "The memory budget").
//
// Receiving. The connection reads from the socket into one buffer of two of the largest frames and
// takes whole frames from it. A frame is used before the next is received, so one frame and the start of
// the next always fit; the payload a receive returns lies in that buffer and is valid only until the next
// receive. The stream sequence of every frame received has to be the one after the last: the transport
// is ordered, so another one is a defect of the sender, and the frame is refused as one whose check
// fails is.
//
// Who calls what. The sending side (Add, SendAsync, PendingBytes) and the receiving side (ReceiveAsync,
// HoldsFrame) share no state but the socket, which carries both directions at once: one task at a time
// uses each side, and the two sides may be used by two tasks at once, as a master sends a child its
// stream while it receives what the child has applied (Engine.Children.ChildConnection). Dispose and
// Reset may come from another thread to end it, and the calls in progress then fail. No lock is held
// across I/O. Before each socket send a master checks its delivery claim (taking the writes lock
// only for possible expiry), then the send and shutdown deadlines under the send timer's lock.
//
// The waits. The master bounds each pending send by SlowPeerTimeout. A following
// child cancels the link on expiry of a taken request or a whole-frame wait. A receive waits for
// the next whole frame at most for the time given, and fails with TimeoutException when it passes; null
// waits until the peer sends, ends the connection, or the token ends the wait.
//
// Memory. A connection begins with two buffers of one frame of the handshake, not charged, and takes the
// full ones, charged to the budget of the node, before anything larger is sent or received: a child at
// once, a master at the turn of the child (TakeFullBuffers). Its owner releases them (ReleaseBacking) once
// both loops are done with their memory (docs/design/storage-and-maintenance.md, "The memory budget").
internal sealed class FrameConnection : IDisposable
{
    // The bytes of the full buffers: the received bytes and the frames to send.
    public static readonly long FullBufferBytes =
        MemoryBudget.ArrayBytes<byte>(2 * Protocol.MaxFrame) + MemoryBudget.ArrayBytes<byte>(Protocol.AppliedAndMaxFrame);

    // The largest frame of the handshake: a Hello or its reply. Waiting and Refuse are smaller.
    private const int HandshakeFrame = Protocol.HeaderSize + Protocol.HelloPayloadSize + Protocol.CheckSize;

    private readonly Socket _socket;

    private readonly MemoryBudget _budget;

    private readonly PeerDeadline? _sendDeadline;

    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? _beforeMasterSend;

    private readonly Action? _checkDelivery;

    // Received bytes: the unread ones lie from _start to _end.
    private byte[] _received;

    // For the tests of the engine: the array the bytes are received into.
    internal byte[] ReceiveArray => _received;

    private int _start;

    private int _end;

    // The frames added and not sent yet.
    private FixedByteWriter _outgoing;

    // Whether the buffers are the full ones, which the budget charges.
    private bool _full;

    // The stream sequence of the last frame added, and of the next frame expected.
    private ulong _added;

    private ulong _expected = 1;

    // A connection of a child: takes the socket, which is connected, and its full buffers at once.
    // BudgetRefusedException when the budget cannot hold them.
    public FrameConnection(Socket socket, MemoryBudget budget)
        : this(socket, budget, sendDeadline: null, beforeMasterSend: null, checkDelivery: null)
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
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? beforeMasterSend, Action? checkDelivery)
    {
        _sendDeadline = sendDeadline;
        _beforeMasterSend = beforeMasterSend;
        _checkDelivery = checkDelivery;
        _socket = socket;
        _socket.NoDelay = true;
        _budget = budget;
        _received = new byte[HandshakeFrame];
        _outgoing = new FixedByteWriter(HandshakeFrame);
    }

    // Replaces the buffers of the handshake by the full ones (see the class), with the bytes received and not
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

    // Whether a frame of the payload length fits beside the frames waiting to be sent (see the class).
    public bool Fits(int payloadLength) =>
        _outgoing.WrittenCount + Protocol.HeaderSize + payloadLength + Protocol.CheckSize <= _outgoing.Capacity;

    // Writes a frame of the kind, with the flags and the payload, into the frames waiting to be sent; its
    // correlation id is 0, as in every frame of the load and of the stream. InvalidOperationException when
    // the frame does not fit (see the class); the frame then takes no stream sequence.
    public void Add(FrameKindEnum kind, uint flags, ReadOnlySpan<byte> payload) =>
        Add(kind, flags, correlationId: 0, payload);

    // The same, for a frame of a forwarded write or of its reply, with the id that pairs the two.
    public void Add(FrameKindEnum kind, uint flags, ulong correlationId, ReadOnlySpan<byte> payload)
    {
        FrameCodec.Write(_outgoing, kind, flags, correlationId, _added + 1, payload);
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

    // Completes when the peer sends a byte or ends the connection, and takes nothing it sent: a receive of
    // no bytes, which the system completes once there is something to read. The token ends the wait.
    public async Task WaitForPeerAsync(CancellationToken cancellationToken) =>
        await _socket.ReceiveAsync(Memory<byte>.Empty, SocketFlags.None, cancellationToken).ConfigureAwait(false);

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
        send is null ? _socket.SendAsync(bytes, SocketFlags.None, cancellationToken) : send(_socket, bytes, cancellationToken);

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
            var sent = await _socket.SendAsync(unsent, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (sent == 0 && _sendDeadline is not null)
            {
                throw new IOException("The child stopped receiving frames.");
            }

            unsent = unsent[sent..];
            _sendDeadline?.Progress(!unsent.IsEmpty);
        }

        _outgoing.ResetWrittenCount();
    }

    // Receives the next frame (see the class). IOException when the peer ended the connection before a
    // whole frame came; LatticeException with ValidationFailed for a frame that is not valid
    // (FrameCodec.TryRead) or out of its order; TimeoutException when no whole frame came within the
    // timeout; OperationCanceledException for the token; a failure of the socket as the socket reports it.
    public ValueTask<ReceivedFrame> ReceiveAsync(TimeSpan? timeout, CancellationToken cancellationToken) =>
        ReceiveAsync(timeout, null, null, cancellationToken);

    // A following child decides its own deadline at each socket completion,
    // including the last one even if the corresponding timer has yet to run.
    // The callback takes true when this read ends the wait, whether with
    // a whole frame or with a validation error.
    public async ValueTask<ReceivedFrame> ReceiveAsync(TimeSpan? timeout, Action<bool>? received,
        Func<CancellationToken, ValueTask>? beforeCompletion, CancellationToken cancellationToken)
    {
        if (TryTake(out var frame))
        {
            return frame;
        }

        // The deadline is made only when the frame has to be waited for, and covers every read of it.
        using var deadline = timeout is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        deadline?.CancelAfter(timeout!.Value);

        try
        {
            while (true)
            {
                MakeRoom();

                if (_end == _received.Length)
                {
                    throw Protocol.Invalid("A frame larger than those of the handshake came before the connection took its full buffers.");
                }

                var read = await _socket.ReceiveAsync(_received.AsMemory(_end), SocketFlags.None, deadline?.Token ?? cancellationToken).ConfigureAwait(false);

                if (read == 0)
                {
                    throw new IOException("The peer ended the connection.");
                }

                if (beforeCompletion is not null)
                {
                    await beforeCompletion(cancellationToken).ConfigureAwait(false);
                }

                _end += read;
                bool complete;
                try
                {
                    complete = TryTake(out frame);
                }
                catch (LatticeException)
                {
                    // Invalid bytes end this wait too. Check for expiry before
                    // reporting the protocol error, even if the timer ran late.
                    received?.Invoke(true);
                    throw;
                }

                received?.Invoke(complete);
                if (complete)
                {
                    return frame;
                }
            }
        }
        catch (OperationCanceledException) when (deadline is not null && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No frame arrived from the peer within {timeout}.");
        }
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

    // Ends the connection in order: what was sent arrives, then the end.
    public void Dispose()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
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
