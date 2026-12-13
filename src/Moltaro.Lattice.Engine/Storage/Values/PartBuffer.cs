using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Storage.Values;

// A walk writes whole parts into previously reserved storage. Ordinary
// keys have one contiguous destination. Only a key larger than an array
// has a directory, with a count at the start of each segment so that a
// reader can skip the unused tail before the next part. All offsets are
// in elements, including when a char array holds more than 2 GiB.
internal ref struct PartBuffer<T> where T : unmanaged
{
    private readonly T[][]? _segments;
    private int _index;
    private Span<T> _current;
    private int _used;

    public PartBuffer(Array storage, int start)
    {
        if (storage is T[] flat)
        {
            _current = flat.AsSpan(start);
        }
        else
        {
            _segments = (T[][])storage;
            _current = _segments[0].AsSpan(Prefix);
        }
    }

    public static int Prefix => sizeof(int) / Unsafe.SizeOf<T>();

    public static ReadOnlySpan<T> Used(T[] segment)
    {
        var count = MemoryMarshal.Read<int>(MemoryMarshal.AsBytes(segment.AsSpan(0, Prefix)));
        return segment.AsSpan(Prefix, count);
    }

    public static long SegmentBytes(int count, int length) =>
        count * (IntPtr.Size + (long)length * Unsafe.SizeOf<T>());

    public static long Bytes(Array storage) => storage is T[][] segments
        ? SegmentBytes(segments.Length, segments[0].Length)
        : (long)storage.Length * Unsafe.SizeOf<T>();

    // A retry can reuse a previous reservation, including one with
    // extra segments. A flat key always uses a flat buffer.
    public static bool Fits(Array? storage, PartSizes size) => storage switch
    {
        T[] flat => size.Segments == 0 && size.Length <= flat.Length,
        T[][] segments => size.Segments > 0 && size.Segments <= segments.Length && size.SegmentLength == segments[0].Length,
        _ => false,
    };

    public Span<T> Room(int bound)
    {
        if (bound > _current.Length - _used)
        {
            Finish();
            _current = _segments![++_index].AsSpan(Prefix);
            _used = 0;
        }

        return _current.Slice(_used, bound);
    }

    public void Advance(int used) => _used += used;

    // A flat key records its length in its place. A segmented one
    // records each length separately, never their sum in an int.
    public readonly int Finish()
    {
        if (_segments is null)
        {
            return _used;
        }

        MemoryMarshal.Write(MemoryMarshal.AsBytes(_segments[_index].AsSpan(0, Prefix)), in _used);
        return 0;
    }
}
