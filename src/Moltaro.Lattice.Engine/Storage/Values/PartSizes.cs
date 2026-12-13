namespace Moltaro.Lattice.Storage.Values;

// The space for a sequence of complete parts, in units of its
// destination array. A single array needs no segment directory.
internal readonly struct PartSizes(long length, int segments = 0, int segmentLength = 0)
{
    public long Length { get; } = length;

    public int Segments { get; } = segments;

    public int SegmentLength { get; } = segmentLength;

    public long SegmentBytes<T>() where T : unmanaged =>
        PartBuffer<T>.SegmentBytes(Segments, SegmentLength);

    public T[][] AllocateSegments<T>()
    {
        var segments = new T[Segments][];
        for (var index = 0; index < segments.Length; index++)
        {
            segments[index] = new T[SegmentLength];
        }

        return segments;
    }

    // Count in one pass, so finding that the last part would overflow a
    // single array never requires a second walk under read protection.
    // Only the segmented form needs a used-length prefix per segment.
    internal struct Counter
    {
        private readonly int _limit;
        private readonly int _capacity;
        private readonly int _prefix;
        private long _total;
        private int _segments;
        private int _remaining;

        public Counter(int maxArrayLength, int longestPart, int prefix)
        {
            _limit = maxArrayLength;
            _capacity = Math.Min(maxArrayLength - prefix, longestPart);
            _prefix = prefix;
        }

        public void Add(int units)
        {
            _total = checked(_total + units);
            if (units > _remaining)
            {
                _remaining = _capacity;
                _segments++;
            }

            _remaining -= units;
        }

        public readonly PartSizes Size => _total <= _limit
            ? new PartSizes(_total)
            : new PartSizes(_total, _segments, _capacity + _prefix);
    }
}
