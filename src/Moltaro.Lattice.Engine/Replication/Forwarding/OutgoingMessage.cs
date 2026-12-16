using System.Buffers;
using System.Buffers.Binary;

namespace Moltaro.Lattice.Replication.Forwarding;

// The bytes of one forwarded write or of one reply as they are sent: the announced length, the length of
// the body (UInt64), then the body, written through this IBufferWriter and cut into the payloads of its
// frames as it is written (ForwardEncoding), so that a large write is never held as one array. Each piece the writer holds is the payload of one frame, at most
// Protocol.MaxDataPayload bytes, the first beginning with the announced length, which Complete writes; a
// request of any size is held in pieces of a frame each, so that nothing of it lies in the large object
// heap, and a small one takes one small array, which grows while it is written.
//
// A span asked for is given whole in one piece: when the piece being written cannot give it, that piece
// ends shorter than a frame and the next one begins. A receiver takes any cut (Protocol, MessageAssembler).
//
// One thread at a time writes a message; once it is complete, the sender of the connection reads its
// pieces, and nothing writes it any more but the sender, which writes the time left of a request in place
// at take (ForwardEncoding.WriteTimeLeft).
internal sealed class OutgoingMessage : IBufferWriter<byte>
{
    // The first capacity of a piece, enough for the body of a small write without growing.
    private const int FirstCapacity = 512;

    private readonly List<byte[]> _pieces = [];

    private readonly List<int> _lengths = [];

    private byte[] _current;

    private int _used;

    public OutgoingMessage()
    {
        _current = new byte[FirstCapacity];
        _used = sizeof(ulong);
    }

    // The bytes of the body written so far.
    public long BodyLength { get; private set; }

    // The frames of the message, once it is complete.
    public int FrameCount => _pieces.Count;

    // For tests that observe the lifetime of the encoded payload independently of its owner.
    internal WeakReference WatchFirstPayload() => new(_pieces[0]);

    // For the tests of the engine: the bytes of the arrays of the pieces, once the message is complete.
    internal long HeldBytes => _pieces.Sum(piece => (long)piece.Length);

    // Sizes the pieces for the bytes the body still has to write: the piece being written is replaced once by
    // one that holds what it holds and those bytes, up to a frame, and each later piece holds what is left, up
    // to a frame. Not built yet.
    public void SizeRest(long bytes) => throw new NotSupportedException("A message sized from the length of its body is not built yet.");

    // The payload of a frame of the message, once it is complete.
    public ReadOnlySpan<byte> Frame(int index) => _pieces[index].AsSpan(0, _lengths[index]);

    // The bytes of the payload of a frame of the message, once it is complete.
    public int FrameLength(int index) => _lengths[index];

    // Copies the payload of a frame of the message, once it is complete, into a destination of its length.
    public void CopyFrame(int index, Span<byte> destination) => Frame(index).CopyTo(destination);

    // The bytes of the body in its first frame, once it is complete.
    public Span<byte> BodyStart => _pieces[0].AsSpan(sizeof(ulong), _lengths[0] - sizeof(ulong));

    // Ends the body: its length goes into the first frame. Nothing is written afterwards.
    public void Complete()
    {
        _pieces.Add(_current);
        _lengths.Add(_used);
        BinaryPrimitives.WriteUInt64LittleEndian(_pieces[0], (ulong)BodyLength);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sizeHint, Protocol.MaxDataPayload);

        var wanted = Math.Max(sizeHint, 1);

        if (_current.Length - _used < wanted)
        {
            if (_used + wanted <= Protocol.MaxDataPayload)
            {
                // The piece grows, up to a frame's worth.
                var grown = new byte[Math.Min(Protocol.MaxDataPayload, Math.Max(2 * _current.Length, _used + wanted))];

                _current.AsSpan(0, _used).CopyTo(grown);
                _current = grown;
            }
            else
            {
                _pieces.Add(_current);
                _lengths.Add(_used);
                _current = new byte[Protocol.MaxDataPayload];
                _used = 0;
            }
        }

        return _current.AsMemory(_used);
    }

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _current.Length - _used);

        _used += count;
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
}
