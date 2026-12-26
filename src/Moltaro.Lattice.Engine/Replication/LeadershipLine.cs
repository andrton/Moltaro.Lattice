using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Replication;

// The leaderships that wrote the history a node holds, oldest first (docs/decisions/session-consistency.md, "A position
// names its leadership"): it tells which of them wrote a sequence and where each ended, which is where the next one began.
// A Durable master has it from its store (LatticePersistenceHead.Leaderships), a child from the HelloReply of its master.
// Immutable.
internal sealed class LeadershipLine
{
    // The most leaderships a line holds, the bound LatticePersistenceHead.Leaderships promises.
    public const int Longest = 1_000;

    // Each leadership and the sequence after which it wrote. The first is always 0, for what lies before those kept.
    private readonly LatticePersistenceLeadership[] _leaderships;

    private LeadershipLine(LatticePersistenceLeadership[] leaderships)
    {
        _leaderships = leaderships;
    }

    // The line of a MemoryOnly master: leadership 0 writes everything.
    public static LeadershipLine Empty { get; } = new([default]);

    // The leaderships kept, without 0.
    public ReadOnlySpan<LatticePersistenceLeadership> Kept => _leaderships.AsSpan(1);

    // Whether both lines hold the same leaderships.
    public bool Matches(LeadershipLine other) => Kept.SequenceEqual(other.Kept);

    // The leadership that writes now: the newest.
    public long Current => _leaderships[^1].Number;

    // The bytes of its array; 0 for Empty, which every instance shares.
    public long Bytes => Kept.IsEmpty ? 0 : MemoryBudget.ArrayBytes<LatticePersistenceLeadership>(_leaderships.Length);

    // The line of the leaderships given, or null when they are more than Longest or do not ascend, from above 0, in both
    // members. Only the start of the first may be 0.
    public static LeadershipLine? TryCreate(ReadOnlySpan<LatticePersistenceLeadership> kept)
    {
        if (kept.IsEmpty)
        {
            return Empty;
        }

        if (kept.Length > Longest)
        {
            return null;
        }

        LatticePersistenceLeadership[] leaderships = [default, .. kept];
        for (var place = 1; place < leaderships.Length; place++)
        {
            var (before, leadership) = (leaderships[place - 1], leaderships[place]);
            if (leadership.Number <= before.Number || (place > 1 && leadership.StartSequence <= before.StartSequence))
            {
                return null;
            }
        }

        return new LeadershipLine(leaderships);
    }

    // The position of the sequence, which names the leadership that wrote it. The search starts at the newest, so a
    // sequence of the current leadership is found at the first step.
    public LatticePosition PositionOf(ulong history, ulong sequence)
    {
        var place = _leaderships.Length - 1;
        while (place > 0 && _leaderships[place].StartSequence >= sequence)
        {
            place--;
        }

        return new LatticePosition(history, _leaderships[place].Number, sequence);
    }

    // The last sequence the leadership wrote: any for the current one, and null for one that is not in the line. The
    // search starts at the newest.
    public ulong? EndOf(long leadership)
    {
        var end = ulong.MaxValue;
        for (var place = _leaderships.Length - 1; place >= 0; place--)
        {
            if (_leaderships[place].Number == leadership)
            {
                return end;
            }

            end = _leaderships[place].StartSequence;
        }

        return null;
    }
}
