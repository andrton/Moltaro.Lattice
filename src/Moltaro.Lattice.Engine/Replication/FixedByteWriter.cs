using System.Buffers;

namespace Moltaro.Lattice.Replication;

// A contiguous byte buffer of a fixed capacity, whose owner charges its array (FrameConnection). It never
// grows: a write beyond the capacity is refused with InvalidOperationException and leaves the buffer as it
// was, so its owner checks the room before it writes (FrameConnection.Fits). The owner serializes the writes
// and drops it only after the last borrower of its memory has left.
internal sealed class FixedByteWriter(int capacity) : IBufferWriter<byte>
{
    private readonly byte[] _buffer = new byte[capacity];

    private int _written;

    public int WrittenCount => _written;

    // The length of the array.
    public int Capacity => _buffer.Length;

    public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _buffer.Length - _written);
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        var needed = Math.Max(sizeHint, 1);
        if (needed > _buffer.Length - _written)
        {
            throw new InvalidOperationException($"{needed} bytes do not fit beside the {_written} bytes written in a buffer of {_buffer.Length} bytes, which never grows: its owner checks the room before it writes.");
        }

        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public void ResetWrittenCount() => _written = 0;
}
