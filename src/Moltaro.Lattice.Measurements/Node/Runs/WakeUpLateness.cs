namespace Moltaro.Lattice.Measurements.Node.Runs;

// How late the wake-ups of the issuing threads came after their scheduled starts, for the overhead of a
// latency run: counted in buckets of one microsecond up to LatenessBuckets, a later wake-up in the last
// bucket, with the exact maximum kept apart. A rank is the nearest rank, to the microsecond. Each stream
// counts its own and the loop adds them up when the stream stops; it is used by one thread at a time.
internal sealed class WakeUpLateness
{
    // The buckets of one microsecond; the lateness of the open loop's wake-ups measured so far stays far
    // under this, and a later one only loses its place among the ranks, never its maximum.
    private const int LatenessBuckets = 10_000;

    private readonly long[] _buckets = new long[LatenessBuckets + 1];

    private long _latestNanoseconds;

    public long Count { get; private set; }

    public TimeSpan Maximum => TimeSpan.FromTicks(_latestNanoseconds / 100);

    // Counts a wake-up the nanoseconds given late.
    public void Add(long nanoseconds)
    {
        _buckets[(int)Math.Min(nanoseconds / 1_000, LatenessBuckets)]++;
        _latestNanoseconds = Math.Max(_latestNanoseconds, nanoseconds);
        Count++;
    }

    // Adds the wake-ups of another stream to these.
    public void Merge(WakeUpLateness other)
    {
        ArgumentNullException.ThrowIfNull(other);

        for (var bucket = 0; bucket <= LatenessBuckets; bucket++)
        {
            _buckets[bucket] += other._buckets[bucket];
        }

        _latestNanoseconds = Math.Max(_latestNanoseconds, other._latestNanoseconds);
        Count += other.Count;
    }

    // The nearest rank of the percent given, to the microsecond; zero when there was no wake-up.
    public TimeSpan Rank(int percent)
    {
        if (Count == 0)
        {
            return TimeSpan.Zero;
        }

        var rank = (Count * percent + 99) / 100;
        var counted = 0L;
        var bucket = 0;

        for (; bucket < LatenessBuckets; bucket++)
        {
            counted += _buckets[bucket];

            if (counted >= rank)
            {
                break;
            }
        }

        return TimeSpan.FromMicroseconds(bucket);
    }
}
