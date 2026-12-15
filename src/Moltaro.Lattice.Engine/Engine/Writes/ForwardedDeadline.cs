namespace Moltaro.Lattice.Engine.Writes;

// Until when a master waits for a forwarded write: half of the time its call had left when the child took
// it, counted from the arrival of its request on the operation clock (docs/design/milestone-1-engine-contract.md,
// "The requests of a child on the master").
internal readonly record struct ForwardedDeadline(long Arrival, TimeSpan TimeLeft)
{
    // The time a wait of the write may still take; zero or less once the deadline has passed.
    public TimeSpan Left(TimeProvider time) => (TimeLeft / 2) - time.GetElapsedTime(Arrival);

    // When a wait begins: a source the deadline cancels, already cancelled once it has passed. The timer is
    // rounded up to the whole milliseconds the system timer counts, so that it never ends a wait early.
    public CancellationTokenSource Arm(TimeProvider time)
    {
        var left = Left(time);

        return new CancellationTokenSource(left > TimeSpan.Zero ? TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)) : TimeSpan.Zero, time);
    }
}
