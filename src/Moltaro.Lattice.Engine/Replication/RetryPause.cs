namespace Moltaro.Lattice.Replication;

// The pauses between two attempts of a child that failed: from the shortest, doubling after each, to the longest. They are
// the pace of the attempts; what bounds how long a child goes on trying is said where it tries. A value, one for each place
// that retries, used by the one task that retries there.
internal struct RetryPause(TimeSpan shortest, TimeSpan longest)
{
    private readonly TimeSpan _longest = longest;

    private TimeSpan _next = shortest;

    // For a wait for memory, which ends at the first free: this is only how long it goes on when no free is counted.
    public static RetryPause ForMemory => new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));

    // The pause after a failure, and the next one doubled up to the longest.
    public TimeSpan Next()
    {
        var pause = _next;

        _next = pause * 2 < _longest ? pause * 2 : _longest;

        return pause;
    }

    // An earlier attempt would not help: every pause from now on is the longest.
    public void Rest() => _next = _longest;
}
