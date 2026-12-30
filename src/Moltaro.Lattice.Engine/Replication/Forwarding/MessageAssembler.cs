using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Replication.Forwarding;

// Puts forwarded writes or replies together from their frames, one message at a time: the frames of one
// message come one after another, the first beginning with the announced length of its body
// (OutgoingMessage), every frame of it with the same correlation id, the last one marked
// (Protocol.EndsABody) and no other.
//
// What it checks of a frame, before any of it is used:
// - While no message is in progress, the frame begins one: at least the announced length, then no more
//   bytes of the body than it announces, the flag exactly when they complete it.
// - While one is in progress, the frame carries its correlation id and only its next bytes: no more than
//   it still announces, and the flag exactly when they complete it (AnnouncedBody). A frame of another id
//   is a message interleaved with the one in progress, which the transport does not allow.
// Each failure is a LatticeException with ValidationFailed: the peer is not a node of this protocol.
//
// A request may outlive the next receive, so it owns its pieces. A reply of one frame is read in place
// before the next receive. Other replies also own their pieces. Each piece is charged before it is made,
// for the bytes received only (docs/design/storage-and-maintenance.md, "The memory budget"). The caller
// takes the charge of a whole body with TakeCharge and releases it once done with the body, or releases it here
// (ReleaseCharge).
//
// The caller reserves the piece of a frame (PieceBytesOf) before Accept takes the frame. The master refuses an
// oversized request, then checks and drops its remaining frames. A request frame whose piece it could not
// reserve is read in place when it is a whole request, or gives its request up, which is dropped the same way.
// A child cannot discard the outcome of a submitted write: a reply frame whose piece it cannot reserve is not
// accepted, and the follower retries that frame with every earlier piece still in place.
//
// One thread at a time uses an assembler: the task that receives on the connection.
internal sealed class MessageAssembler(MemoryBudget budget)
{
    // The message in progress: its correlation id, its body, whose bytes are still to arrive, whether it is
    // dropped, and the pieces taken so far; nothing is in progress while its body is not.
    private ulong _correlationId;

    private AnnouncedBody _message;

    private bool _dropping;

    private MessagePiece? _first;

    private MessagePiece? _last;

    private long _held;

    // The bytes charged for the pieces of the message in progress, or of the whole body until the caller
    // takes their charge.
    private long _charged;

    // Whether a message is in progress: the next frame continues it, rather than beginning one.
    public bool InProgress => _message.InProgress;

    // The charge of the whole body Accept returned last, which is the caller's from now on; the pieces
    // are no longer the assembler's either.
    public long TakeCharge()
    {
        var charged = _charged;
        _first = null;
        _last = null;
        _held = 0;

        // Last, for the reader on another thread (HoldsCharge): at 0 no piece is held here.
        Volatile.Write(ref _charged, 0);
        return charged;
    }

    // Releases the charge of the whole body Accept returned last, and lets go of its pieces: HoldsCharge is false only once
    // the budget has the bytes back.
    public void ReleaseCharge()
    {
        if (_charged != 0)
        {
            budget.Release(_charged);
            TakeCharge();
        }
    }

    // For the tests of the engine: whether pieces are charged here, read on any thread.
    public bool HoldsCharge => Volatile.Read(ref _charged) != 0;

    // Adds the bytes of each piece of the message in progress, or of the whole body not taken yet.
    public void ReportHeld(List<HeldArray> held)
    {
        for (var piece = _first; piece is not null; piece = (MessagePiece?)piece.Next)
        {
            held.Add(new HeldArray(nameof(MessageAssembler), typeof(byte), piece.Memory.Length));
        }
    }

    // The bytes of the piece Accept takes for the frame, which the caller reserves first; 0 for a frame that takes
    // none: a frame of a request being dropped, a first frame that announces more than the largest body or is too
    // short to announce one, a reply of one frame, read in place, a frame of another message, and one with no byte
    // of the body. Whole is the body of a frame that is a whole message by itself, in place, and empty for any
    // other. Nothing is checked or changed: Accept checks the frame.
    public long PieceBytesOf(in ReceivedFrame frame, long largest, out ReadOnlySequence<byte> whole)
    {
        var payload = frame.Payload;
        whole = default;

        if (_message.InProgress)
        {
            return _dropping || frame.CorrelationId != _correlationId ? 0 : PieceBytes(payload.Length);
        }

        if (payload.Length < sizeof(ulong))
        {
            return 0;
        }

        var announced = BinaryPrimitives.ReadUInt64LittleEndian(payload.Span);
        payload = payload[sizeof(ulong)..];
        if (announced > (ulong)largest)
        {
            return 0;
        }

        if ((ulong)payload.Length == announced)
        {
            whole = new ReadOnlySequence<byte>(payload);
            if (frame.Kind == FrameKindEnum.WriteReply)
            {
                return 0;
            }
        }

        return PieceBytes(payload.Length);
    }

    // Checks the frame and takes it, its piece with the bytes the caller reserved for it (PieceBytesOf), which are
    // the assembler's from the call and released when the frame is not valid. With none reserved for a frame that
    // takes a piece, a frame that is a whole message by itself is returned in place with nothing taken, and any other
    // frame gives its request up: Refused, its pieces released and its later frames dropped. So does every frame the
    // caller gives up, for which it has reserved nothing.
    public MessageStepEnum Accept(in ReceivedFrame frame, long largest, long reserved, bool giveUp, out ulong correlationId,
        out ReadOnlySequence<byte> body)
    {
        var payload = frame.Payload;
        var begins = !_message.InProgress;
        var tooLarge = false;
        bool complete;
        correlationId = frame.CorrelationId;
        body = default;

        try
        {
            if (!begins)
            {
                if (correlationId != _correlationId)
                {
                    throw Protocol.Invalid($"A {frame.Kind} frame of the message {correlationId} arrived in the middle of the message {_correlationId}.");
                }

                complete = _message.Continue(frame, payload.Length, "message", correlationId);
            }
            else
            {
                Debug.Assert(_charged == 0, "The charge of the last whole body was taken before the next message.");
                if (payload.Length < sizeof(ulong))
                {
                    throw Protocol.Invalid($"The first {frame.Kind} frame of a message has {payload.Length} bytes, fewer than its announced length takes.");
                }

                var announced = BinaryPrimitives.ReadUInt64LittleEndian(payload.Span);
                payload = payload[sizeof(ulong)..];
                complete = _message.Begin(frame, announced, (ulong)payload.Length, "message", correlationId);
                _correlationId = correlationId;
                tooLarge = announced > (ulong)largest;

                // A reply must fit a ReadOnlySequence. No release of memory can change that bound.
                if (frame.Kind == FrameKindEnum.WriteReply && tooLarge)
                {
                    throw Protocol.Invalid($"The reply of request {correlationId} announces {announced} bytes, more than a reply can hold.");
                }
            }
        }
        catch
        {
            budget.Release(reserved);
            throw;
        }

        if (_dropping)
        {
            _dropping = !complete;
            return complete ? MessageStepEnum.Dropped : MessageStepEnum.Partial;
        }

        var notReserved = reserved == 0 && !payload.IsEmpty;
        if (begins && complete && notReserved && !tooLarge && !giveUp)
        {
            body = new ReadOnlySequence<byte>(payload);
            return MessageStepEnum.Whole;
        }

        if (tooLarge || notReserved || giveUp)
        {
            budget.Release(TakeCharge());
            _dropping = !complete;
            return MessageStepEnum.Refused;
        }

        Take(payload.Span, reserved);
        if (!complete)
        {
            return MessageStepEnum.Partial;
        }

        body = TakeBody();

        return MessageStepEnum.Whole;
    }

    // Forgets the message in progress, when the connection it arrived on has ended: nothing of it is used.
    public void Reset()
    {
        _message.Reset();
        _dropping = false;
        budget.Release(TakeCharge());
    }

    // The bytes of the piece of a frame that holds the length given of the body: none when it holds no byte.
    private static long PieceBytes(int length) => length == 0 ? 0 : MemoryBudget.ArrayBytes<byte>(length);

    // Copies the bytes into a piece made with the bytes the caller reserved for it, which its charge holds from
    // now on; nothing for no bytes.
    private void Take(ReadOnlySpan<byte> bytes, long reserved)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        MessagePiece piece;
        try
        {
            piece = new MessagePiece(bytes, _held);
        }
        catch
        {
            budget.Release(reserved);
            throw;
        }

        _charged += reserved;
        _last?.Append(piece);
        _first ??= piece;
        _last = piece;
        _held += bytes.Length;
    }

    // The body of the message that is whole. Its pieces and their charge stay with the assembler until the
    // caller takes them (TakeCharge).
    private ReadOnlySequence<byte> TakeBody() =>
        _first is null ? ReadOnlySequence<byte>.Empty : new ReadOnlySequence<byte>(_first, 0, _last!, _last!.Memory.Length);

}
