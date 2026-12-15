using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Replication.Load;

// Cuts the roots of a load into Blocks frames and sends them. The bodies RootAssembler reads on the child:
// - A frame of whole roots: their count, a UInt32, then for each root its length, a UInt64, and its
//   bytes: the type id and the last mutation sequence of the capture, then what BlockExport writes.
//   Every root ends in the frame, so the frame carries Protocol.EndsABody. Small roots share a frame:
//   a root goes into the frame being filled while it fits there.
// - A root that does not fit an empty frame travels in frames of its own: the first holds the count 1,
//   the length of the root and its first bytes, without the flag; each next frame holds only its next
//   bytes, and the last of them carries the flag. The first frame announces the whole length, so the
//   child takes what the root needs once and checks its end.
// Counts and lengths are little-endian.
//
// A root waits in the buffer its capture filled (TransferBuffer) while its frames are sent, and each
// frame is sent before the next is made, so the sender holds one root and one frame at a time outside
// the arena. The frame being filled is sent when the next root does not fit it, and by FlushAsync.
//
// The payload of the frame is charged to the budget given, by the bytes of its array, from before it is
// allocated until the framer is disposed (docs/design/storage-and-maintenance.md, "The memory budget").
// One thread at a time uses a framer: the task of the connection that sends the load.
internal sealed class RootFramer : IDisposable
{
    private const int CountSize = sizeof(uint);

    private const int LengthSize = sizeof(ulong);

    private readonly FrameConnection _connection;

    private readonly MemoryBudget _budget;

    // The payload of the frame being filled; reused for every frame. Empty once the framer is disposed.
    private byte[] _payload;

    // Its bytes in use, the count included, and its roots; 0 and 0 while no frame is being filled.
    private int _used;

    private uint _count;

    // The bytes of the payload, which the budget charges.
    public static readonly long PayloadBytes = MemoryBudget.ArrayBytes<byte>(Protocol.MaxDataPayload);

    // Refused with BudgetRefusedException when the budget cannot hold the payload. Reserved: the caller has
    // reserved PayloadBytes, and the framer holds that charge from now on.
    public RootFramer(FrameConnection connection, MemoryBudget budget, bool reserved = false)
    {
        _connection = connection;
        _budget = budget;
        _payload = reserved ? new byte[Protocol.MaxDataPayload] : budget.Allocate<byte>(Protocol.MaxDataPayload);
    }

    // The roots added so far: the count LoadEnd announces.
    public ulong Roots { get; private set; }

    // Adds the root whose bytes the buffer holds, sending every frame that is complete.
    public async ValueTask AddAsync(TransferBuffer root, CancellationToken cancellationToken)
    {
        var bytes = root.Sequence;

        if (_count > 0 && _used + LengthSize + bytes.Length > _payload.Length)
        {
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        if (CountSize + LengthSize + bytes.Length <= _payload.Length)
        {
            if (_count == 0)
            {
                _used = CountSize;
            }

            BinaryPrimitives.WriteUInt64LittleEndian(_payload.AsSpan(_used), (ulong)bytes.Length);
            _used += LengthSize;
            bytes.CopyTo(_payload.AsSpan(_used));
            _used += (int)bytes.Length;
            _count++;
        }
        else
        {
            await SendAloneAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        Roots++;
    }

    // Sends the frame being filled, if there is one.
    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        if (_count == 0)
        {
            return;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(_payload, _count);
        _connection.Add(FrameKindEnum.Blocks, Protocol.EndsABody, _payload.AsSpan(0, _used));
        _count = 0;
        _used = 0;

        await _connection.SendAsync(cancellationToken).ConfigureAwait(false);
    }

    // Adds the payload, until the framer is disposed. The payload is read once, so that an inspection that
    // races Dispose reports the whole array or nothing.
    public void ReportHeld(List<HeldArray> held)
    {
        var payload = _payload;

        if (payload.Length != 0)
        {
            held.Add(new HeldArray(nameof(RootFramer), typeof(byte), payload.Length));
        }
    }

    // Releases the payload, once the last frame is sent or the load has ended; a second call does nothing.
    public void Dispose()
    {
        _budget.Release(_payload);
        _payload = [];
    }

    // A root larger than a frame, in frames of its own (see the class); no frame is being filled.
    private async ValueTask SendAloneAsync(ReadOnlySequence<byte> bytes, CancellationToken cancellationToken)
    {
        var first = _payload.Length - CountSize - LengthSize;

        BinaryPrimitives.WriteUInt32LittleEndian(_payload, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(_payload.AsSpan(CountSize), (ulong)bytes.Length);
        bytes.Slice(0, first).CopyTo(_payload.AsSpan(CountSize + LengthSize));
        _connection.Add(FrameKindEnum.Blocks, 0, _payload);
        await _connection.SendAsync(cancellationToken).ConfigureAwait(false);

        bytes = bytes.Slice(first);

        while (bytes.Length > 0)
        {
            var part = (int)Math.Min(bytes.Length, _payload.Length);

            bytes.Slice(0, part).CopyTo(_payload);
            bytes = bytes.Slice(part);
            _connection.Add(FrameKindEnum.Blocks, bytes.Length == 0 ? Protocol.EndsABody : 0, _payload.AsSpan(0, part));
            await _connection.SendAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
