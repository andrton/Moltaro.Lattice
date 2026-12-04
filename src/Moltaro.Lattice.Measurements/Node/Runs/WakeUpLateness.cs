namespace Moltaro.Lattice.Measurements.Node.Runs;

// How late the wake-ups of the issuing threads came after their scheduled starts.
internal sealed class WakeUpLateness
{
    public long Count => throw new NotSupportedException();

    public TimeSpan Maximum => throw new NotSupportedException();

    public void Add(long nanoseconds) => throw new NotSupportedException();

    public void Merge(WakeUpLateness other) => throw new NotSupportedException();

    public TimeSpan Rank(int percent) => throw new NotSupportedException();
}
