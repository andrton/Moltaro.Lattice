namespace Moltaro.Lattice.Storage.Values;

// Count in one pass, so finding that the last part would overflow a
// single array never requires a second walk under read protection.
// Only the segmented form needs a used-length prefix per segment.
internal struct PartSizeCounter
{
    private readonly int _limit;
    private readonly int _capacity;
    private readonly int _prefix;
    private long _total;
    private int _segments;
    private int _remaining;

    public PartSizeCounter(int maxArrayLength, int longestPart, int prefix)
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
