namespace Moltaro.Lattice.Engine.Writes;

// The last progress of the calls of one owner to its session, a timestamp of the clock given. The attempt in progress
// writes it (SessionCall.Report, AttemptDeadline.Report); its timer and the waiters of the turn read it without a lock.
internal sealed class AttemptProgress(TimeProvider time)
{
    private long _last;

    public TimeProvider Time => time;

    // 0 before the first progress.
    public long Last => Volatile.Read(ref _last);

    // On the clock of the leadership: since when the store has been silent, the end of the first attempt without a word of it
    // (StoreRecovery); null while it is not. Under the turn, and while a call is waited for under the lock of that call
    // (SessionCall), since a report comes on any thread of the provider.
    public long? SilentSince { get; set; }

    public void Report() => Volatile.Write(ref _last, time.GetTimestamp());
}
