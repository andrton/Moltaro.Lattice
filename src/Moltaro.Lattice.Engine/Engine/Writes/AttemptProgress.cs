namespace Moltaro.Lattice.Engine.Writes;

// The last progress of the calls of one owner to its session, a timestamp of the clock given (AttemptDeadline). Report
// is created once, so that an attempt allocates nothing for it, and writes without a lock: a provider calls it from any
// thread, as often as it takes more of a call (ILatticePersistenceSession.CommitAsync, reportProgress).
internal sealed class AttemptProgress
{
    private long _last;

    public AttemptProgress(TimeProvider time)
    {
        Time = time;
        Report = () => Volatile.Write(ref _last, time.GetTimestamp());
    }

    public TimeProvider Time { get; }

    public Action Report { get; }

    // 0 before the first report.
    public long Last => Volatile.Read(ref _last);
}
