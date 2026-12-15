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
// takes the charge of a whole body with TakeCharge and releases it once done with the body.
//
// The master refuses an oversized request, then checks and drops its remaining frames. A request frame whose
// piece the budget cannot hold changes nothing (NeedsMemory): the master takes it again once it has reserved the
// piece (AcceptReserved), or gives the request up and drops it the same way (Refuse). A child cannot discard
// the outcome of a submitted write. A refused reply frame changes nothing so the follower can retry that frame
// with every earlier piece still in place.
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
        _charged = 0;
        _first = null;
        _last = null;
        _held = 0;
        return charged;
    }

    // Adds the bytes of each piece of the message in progress, or of the whole body not taken yet.
    public void ReportHeld(List<HeldArray> held)
    {
        for (var piece = _first; piece is not null; piece = (MessagePiece?)piece.Next)
        {
            held.Add(new HeldArray(nameof(MessageAssembler), typeof(byte), piece.Memory.Length));
        }
    }

    // The bytes the piece of the frame that NeedsMemory was returned for takes.
    public long PieceBytes { get; private set; }

    // The body of the message in progress, as far as its pieces hold it.
    public ReadOnlySequence<byte> Received => TakeBody();

    // Checks the frame against a copy of the progress until the budget has accepted its piece. NeedsMemory for a
    // request frame whose piece the budget refuses: nothing changes, and body holds the body of the frame in place
    // when the frame alone is a whole message.
    public MessageStepEnum Accept(in ReceivedFrame frame, long largest, out ulong correlationId, out ReadOnlySequence<byte> body) =>
        Accept(frame, largest, TakeEnum.Reserve, out correlationId, out body);

    // Takes the frame that NeedsMemory was returned for, once the caller has reserved PieceBytes for its piece.
    public MessageStepEnum AcceptReserved(in ReceivedFrame frame, long largest, out ulong correlationId, out ReadOnlySequence<byte> body) =>
        Accept(frame, largest, TakeEnum.Reserved, out correlationId, out body);

    // Gives up the request of the frame that NeedsMemory was returned for: its pieces are released, and its later
    // frames are dropped.
    public void Refuse(in ReceivedFrame frame, long largest) => Accept(frame, largest, TakeEnum.Refuse, out _, out _);

    private MessageStepEnum Accept(in ReceivedFrame frame, long largest, TakeEnum take, out ulong correlationId, out ReadOnlySequence<byte> body)
    {
        var payload = frame.Payload;
        var begins = !_message.InProgress;
        var progress = _message;
        var tooLarge = false;
        bool complete;
        correlationId = frame.CorrelationId;
        body = default;

        if (progress.InProgress)
        {
            if (correlationId != _correlationId)
            {
                throw Protocol.Invalid($"A {frame.Kind} frame of the message {correlationId} arrived in the middle of the message {_correlationId}.");
            }

            complete = progress.Continue(frame, payload.Length, "message", correlationId);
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
            complete = progress.Begin(frame, announced, (ulong)payload.Length, "message", correlationId);
            tooLarge = announced > (ulong)largest;

            if (frame.Kind == FrameKindEnum.WriteReply)
            {
                // A reply must fit a ReadOnlySequence. No release of memory can change that bound.
                if (tooLarge)
                {
                    throw Protocol.Invalid($"The reply of request {correlationId} announces {announced} bytes, more than a reply can hold.");
                }

                if (complete)
                {
                    body = new ReadOnlySequence<byte>(payload);
                    return MessageStepEnum.Whole;
                }
            }
        }

        if (_dropping)
        {
            _message = progress;
            _dropping = !complete;
            return complete ? MessageStepEnum.Dropped : MessageStepEnum.Partial;
        }

        var refused = tooLarge || take == TakeEnum.Refuse;
        if (!refused && !TryTake(payload.Span, reserved: take == TakeEnum.Reserved))
        {
            if (frame.Kind == FrameKindEnum.WriteReply)
            {
                return MessageStepEnum.Refused;
            }

            PieceBytes = MemoryBudget.ArrayBytes<byte>(payload.Length);
            if (begins && complete)
            {
                body = new ReadOnlySequence<byte>(payload);
            }

            return MessageStepEnum.NeedsMemory;
        }

        _message = progress;
        _correlationId = correlationId;
        if (refused)
        {
            if (_charged != 0)
            {
                budget.Release(TakeCharge());
            }

            _dropping = !complete;
            return MessageStepEnum.Refused;
        }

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

    // Copies the bytes into a piece charged before it is made, or with the bytes the caller reserved for it. A
    // refusal keeps the earlier pieces.
    private bool TryTake(ReadOnlySpan<byte> bytes, bool reserved)
    {
        if (bytes.IsEmpty)
        {
            return true;
        }

        var bytesOfPiece = MemoryBudget.ArrayBytes<byte>(bytes.Length);
        if (!reserved && !budget.TryReserve(bytesOfPiece))
        {
            return false;
        }

        MessagePiece piece;
        try
        {
            piece = new MessagePiece(bytes, _held);
        }
        catch
        {
            budget.Release(bytesOfPiece);
            throw;
        }

        _charged += bytesOfPiece;
        _last?.Append(piece);
        _first ??= piece;
        _last = piece;
        _held += bytes.Length;
        return true;
    }

    // The body of the message that is whole. Its pieces and their charge stay with the assembler until the
    // caller takes them (TakeCharge).
    private ReadOnlySequence<byte> TakeBody() =>
        _first is null ? ReadOnlySequence<byte>.Empty : new ReadOnlySequence<byte>(_first, 0, _last!, _last!.Memory.Length);

    // How a frame's piece is taken: reserved here, reserved by the caller, or not at all, as the request is given up.
    private enum TakeEnum
    {
        Reserve,
        Reserved,
        Refuse,
    }
}
