using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Replication.Forwarding;

// The bytes of one forwarded write or of one reply as they are sent: the length of the body (UInt64), then the
// body, cut into frames of Protocol.MaxDataPayload bytes but the last. The message holds what is written
// through this IBufferWriter in pieces of a frame's worth, sized from what SizeRest says is left, so that nothing
// lies in the large object heap; a sequence it refers to (Refer) stays where it is and is copied into its frames
// as they are added. One thread writes it; once complete, only the sender reads it and writes the time left.
internal sealed class OutgoingMessage : IBufferWriter<byte>
{
    // The first capacity of a piece, enough for the body of a small write without growing.
    internal const int FirstCapacity = 512;

    private const int FrameBytes = Protocol.MaxDataPayload;

    // The pieces of the bytes written, each a frame's worth but the current one, the length prefix first.
    private readonly List<byte[]> _pieces = [];

    private byte[] _current;

    private int _used;

    // The bytes written, prefix included, at which SizeRest says the bytes written end; -1 while it has not.
    private long _plannedEnd = -1;

    // A span asked for that the current piece cannot give whole is given here, and Advance copies what is written
    // into the end of the piece and the start of the next one (_spilling).
    private byte[]? _spill;

    private bool _spilling;

    // The references of a chunk: as many as keep its array in the small object heap, 81,944 bytes.
    private const int ReferencesPerChunk = 2_048;

    // The sequences the body refers to, each with where it starts in the message and the bytes referred before it, in
    // chunks sized once from their number (SizeReferences).
    private (long Start, long Before, ReadOnlySequence<byte> Bytes)[][]? _referred;

    private int _referredCount;

    // The first piece is borrowed from the shared pool until SizeRest, a growth or Complete replaces it by an array of
    // the message, so that a complete message holds only arrays of its own, of its charged length.
    private bool _borrowed;

    public OutgoingMessage()
    {
        _current = ArrayPool<byte>.Shared.Rent(FirstCapacity);
        _borrowed = true;
        _used = sizeof(ulong);
    }

    // The bytes of the body, those it refers to included.
    public long BodyLength { get; private set; }

    // The bytes of the body it refers to, which their owner holds and charges.
    public long ReferredLength { get; private set; }

    // The bytes of the body the message holds itself, which its sender charges.
    public long ChargedLength => BodyLength - ReferredLength;

    // The bytes of the arrays of the references, which its sender charges beside the body.
    public long ReferenceBytes { get; private set; }

    // The frames of the message, once it is complete.
    public int FrameCount => (int)((Length + FrameBytes - 1) / FrameBytes);

    // For tests that observe the lifetime of the encoded payload independently of its owner.
    internal WeakReference WatchFirstPayload() => new(_pieces[0]);

    // For the tests of the engine: the piece being written.
    internal byte[] CurrentPiece => _current;

    // For the tests of the engine: the bytes of the arrays of the pieces, once the message is complete.
    internal long HeldBytes => _pieces.Sum(piece => (long)piece.Length);

    // For the inspection of the tests: the arrays of the references, charged beside the body (ReferenceBytes).
    public void ReportReferences(List<HeldArray> held)
    {
        if (_referred is null)
        {
            return;
        }

        held.Add(new HeldArray(nameof(OutgoingMessage), typeof((long, long, ReadOnlySequence<byte>)[]), _referred.Length));
        foreach (var chunk in _referred)
        {
            held.Add(new HeldArray(nameof(OutgoingMessage), typeof((long, long, ReadOnlySequence<byte>)), chunk.Length));
        }
    }

    // The bytes of the body in the first piece, once it is complete; the head of a request lies there.
    public Span<byte> BodyStart => _pieces[0].AsSpan(sizeof(ulong));

    // The length prefix and the body.
    private long Length => sizeof(ulong) + BodyLength;

    // The bytes written so far, prefix included; every piece before the current one is a frame's worth.
    private long Written => ((long)_pieces.Count * FrameBytes) + _used;

    // Sizes the pieces for the bytes still to be written: the current piece is replaced once by one that holds what
    // it holds and those bytes, up to a frame, and each later piece holds what is left, up to a frame. A writer that
    // writes more still gets every byte, in pieces that grow.
    public void SizeRest(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        Debug.Assert(!_spilling, "No span is pending when the rest is sized.");

        _plannedEnd = Written + bytes;
        var length = (int)Math.Min(FrameBytes, _used + bytes);
        if (length != _current.Length || _borrowed)
        {
            Replace(length);
        }
    }

    // Makes room for the number of sequences the body will refer to (Refer), in chunks that are not resized.
    public void SizeReferences(int count)
    {
        Debug.Assert(_referred is null, "The references are sized once.");
        if (count == 0)
        {
            return;
        }

        _referred = new (long, long, ReadOnlySequence<byte>)[(count + ReferencesPerChunk - 1) / ReferencesPerChunk][];
        ReferenceBytes = MemoryBudget.ArrayBytes<(long, long, ReadOnlySequence<byte>)[]>(_referred.Length);
        for (var chunk = 0; chunk < _referred.Length; chunk++)
        {
            var length = Math.Min(ReferencesPerChunk, count - (chunk * ReferencesPerChunk));
            _referred[chunk] = new (long, long, ReadOnlySequence<byte>)[length];
            ReferenceBytes += MemoryBudget.ArrayBytes<(long, long, ReadOnlySequence<byte>)>(length);
        }
    }

    // Adds bytes to the body that their owner holds until the message is let go of, and that the message does not
    // copy: they go into its frames as they are added (AddFrame). The references are sized first (SizeReferences).
    public void Refer(ReadOnlySequence<byte> bytes)
    {
        Debug.Assert(!_spilling, "No span is pending when bytes are referred to.");
        if (bytes.IsEmpty)
        {
            return;
        }

        var index = _referredCount++;
        _referred![index / ReferencesPerChunk][index % ReferencesPerChunk] = (Length, ReferredLength, bytes);
        BodyLength += bytes.Length;
        ReferredLength += bytes.Length;
    }

    // The bytes of the payload of a frame of the message, once it is complete.
    public int FrameLength(int index) => (int)Math.Min(FrameBytes, Length - ((long)index * FrameBytes));

    // Copies the payload of a frame of the message, once it is complete, into a destination of its length.
    public void CopyFrame(int index, Span<byte> destination)
    {
        var position = (long)index * FrameBytes;
        var referred = _referredCount;
        var next = FirstReferredAfter(position);

        while (!destination.IsEmpty)
        {
            int copied;
            if (next < referred && Referred(next).Start <= position)
            {
                var (start, _, bytes) = Referred(next);
                var offset = position - start;
                copied = (int)Math.Min(bytes.Length - offset, destination.Length);
                bytes.Slice(offset, copied).CopyTo(destination);
                if (offset + copied == bytes.Length)
                {
                    next++;
                }
            }
            else
            {
                // Written bytes up to the next sequence referred to; their place among the pieces skips those before.
                var end = next < referred ? Referred(next).Start : Length;
                var before = next < referred ? Referred(next).Before : ReferredLength;
                copied = (int)Math.Min(end - position, destination.Length);
                CopyWritten(position - before, destination[..copied]);
            }

            destination = destination[copied..];
            position += copied;
        }
    }

    // Adds a frame of the message, once it is complete, to the frames the connection sends, the last one marked.
    public void AddFrame(FrameConnection connection, FrameKindEnum kind, ulong correlationId, int index)
    {
        var length = FrameLength(index);
        var frame = connection.OpenFrame(kind, index == FrameCount - 1 ? Protocol.EndsABody : 0, correlationId, length);

        CopyFrame(index, frame.Slice(Protocol.HeaderSize, length));
        connection.SealFrame(frame);
    }

    // Ends the body: the last piece keeps only what it holds, and the length goes into the first. Nothing is
    // written afterwards.
    public void Complete()
    {
        Debug.Assert(!_spilling, "No span is pending when the message is complete.");
        if (_used > 0)
        {
            if (_used < _current.Length || _borrowed)
            {
                Replace(_used);
            }

            _pieces.Add(_current);
        }

        _spill = null;
        BinaryPrimitives.WriteUInt64LittleEndian(_pieces[0], (ulong)BodyLength);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sizeHint, FrameBytes);

        var wanted = Math.Max(sizeHint, 1);
        _spilling = false;

        if (_current.Length - _used < wanted && _current.Length < FrameBytes)
        {
            // Unsized, or more than SizeRest said: the piece grows, up to a frame's worth.
            Replace(Math.Min(FrameBytes, Math.Max(2 * _current.Length, _used + wanted)));
        }

        var room = _current.Length - _used;
        if (room >= wanted)
        {
            return _current.AsMemory(_used);
        }

        if (room == 0)
        {
            NextPiece(wanted);
            return _current;
        }

        if (_spill is null || _spill.Length < wanted)
        {
            _spill = new byte[wanted];
        }

        _spilling = true;
        return _spill.AsMemory(0, wanted);
    }

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (_spilling)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _spill!.Length);
            _spilling = false;

            var first = Math.Min(count, _current.Length - _used);
            _spill.AsSpan(0, first).CopyTo(_current.AsSpan(_used));
            _used += first;
            if (count > first)
            {
                NextPiece(count - first);
                _spill.AsSpan(first, count - first).CopyTo(_current);
                _used = count - first;
            }
        }
        else
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _current.Length - _used);
            _used += count;
        }

        BodyLength += count;
    }

    // Copies the bytes into the body, across as many pieces as they need.
    public void Write(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var place = GetSpan();
            var count = Math.Min(place.Length, bytes.Length);

            bytes[..count].CopyTo(place);
            Advance(count);
            bytes = bytes[count..];
        }
    }

    private void Replace(int length)
    {
        var replaced = new byte[length];

        _current.AsSpan(0, _used).CopyTo(replaced);
        if (_borrowed)
        {
            _borrowed = false;
            ArrayPool<byte>.Shared.Return(_current);
        }

        _current = replaced;
    }

    // After a full piece: the next one holds what SizeRest says is left, up to a frame, and at least what is wanted.
    private void NextPiece(int wanted)
    {
        Debug.Assert(_used == FrameBytes, "Every piece but the last is a frame's worth.");

        _pieces.Add(_current);
        _used = 0;
        var left = _plannedEnd < 0 ? FrameBytes : _plannedEnd - Written;
        _current = new byte[(int)Math.Clamp(left, wanted, FrameBytes)];
    }

    private ref readonly (long Start, long Before, ReadOnlySequence<byte> Bytes) Referred(int index) =>
        ref _referred![index / ReferencesPerChunk][index % ReferencesPerChunk];

    // The first sequence referred to that ends after the position, or the count of them.
    private int FirstReferredAfter(long position)
    {
        var low = 0;
        var high = _referredCount;
        while (low < high)
        {
            var middle = (low + high) / 2;
            var (start, _, bytes) = Referred(middle);
            if (start + bytes.Length <= position)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private void CopyWritten(long from, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            var piece = _pieces[(int)(from / FrameBytes)];
            var offset = (int)(from % FrameBytes);
            var count = Math.Min(piece.Length - offset, destination.Length);

            piece.AsSpan(offset, count).CopyTo(destination);
            destination = destination[count..];
            from += count;
        }
    }
}
