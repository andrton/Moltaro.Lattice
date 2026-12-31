namespace Moltaro.Lattice.Engine.Writes;

// The last progress of the calls of one owner to its session, a timestamp of the clock given. The attempt in progress
// writes it (SessionCall.Report, AttemptDeadline.Report); its timer and the waiters of the turn read it without a lock.
internal sealed class AttemptProgress(TimeProvider time)
{
    private long _last;
    private volatile bool _hasStalled;

    public TimeProvider Time => time;

    // 0 before the first progress.
    public long Last => Volatile.Read(ref _last);

    // Whether the time of an attempt passed without progress and the store has not been reached since.
    public bool HasStalled
    {
        get => _hasStalled;
        set => _hasStalled = value;
    }

    public void Report()
    {
        Volatile.Write(ref _last, time.GetTimestamp());
        _hasStalled = false;
    }
}
