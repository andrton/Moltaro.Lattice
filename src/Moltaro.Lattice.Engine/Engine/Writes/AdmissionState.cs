using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Moltaro.Lattice.Engine.Writes;

// The last confirmed UTC floor, the generations that can still admit, are inside their window or have outstanding
// promises, and the last generation retired, whose receipts are removed. Each candidate is private to one provider
// call; only a commit installs it. A generation below the ranges can never be issued again
// (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering").
internal sealed class AdmissionState
{
    // The generations First to Last of one retention: generation g starts Period after g - 1, so the state does not
    // grow with the generations of one retention. Promise bounds what any of them promised, after its start.
    private readonly record struct Range(long First, long Last, long Start, long Retention, long Promise)
    {
        public long StartOf(long generation) => Start + ((generation - First) * Period);
    }

    private const int Version = 2;
    private const int HeaderSize = sizeof(int) + (3 * sizeof(long));
    private const int RangeSize = 5 * sizeof(long);
    private const int DigestSize = SHA256.HashSizeInBytes;
    private static readonly long Period = WriteCoordinator.GenerationDuration.Ticks;

    private readonly Range[] _ranges;
    private readonly long _firstOpen;

    private AdmissionState(long floor, long firstOpen, long retired, Range[] ranges)
    {
        Floor = floor;
        _firstOpen = firstOpen;
        Retired = retired;
        _ranges = ranges;
    }

    public long Floor { get; }

    // The last generation whose receipts may be removed: every one at or below it has expired.
    public long Retired { get; }

    // The last generation that may be retired: every generation below the ranges has expired.
    public long Retirable => _ranges[0].First - 1;

    public long Generation => _ranges[^1].Last;
    public long Retention => _ranges[^1].Retention;
    public bool Due(long now) => UntilDue(now) <= 0;

    // The ticks until the current generation is due to rotate; 0 or less once it is.
    public long UntilDue(long now) => _ranges[^1].StartOf(Generation) + Period - now;

    // A receipt of a generation expires no earlier than the start of the generation plus its window.
    // Until then an absent receipt proves that the ID never committed, so it may still be admitted.
    public bool Accepts(long generation)
    {
        if (generation >= _firstOpen && generation <= Generation)
        {
            return true;
        }

        var index = IndexOf(generation);
        return index >= 0 && Floor < _ranges[index].StartOf(generation) + _ranges[index].Retention;
    }

    // An ID with a receipt expires when the floor reaches the expiry of its receipt; one without when its
    // generation no longer accepts.
    public bool Expired(LatticeOperationId id, LatticePersistenceReceipt? receipt) =>
        receipt is { } found ? Floor >= found.Admission.ExpiresAt.UtcTicks : !Accepts(id.Generation);

    private int IndexOf(long generation)
    {
        for (var index = 0; index < _ranges.Length; index++)
        {
            if (generation >= _ranges[index].First && generation <= _ranges[index].Last)
            {
                return index;
            }
        }

        return -1;
    }

    public static AdmissionState Open(LatticePersistenceHead head, long now, long retention)
    {
        if (head.AdmissionState.IsEmpty)
        {
            if (head.Sequence != 0 || head.LastRootId != 0)
            {
                throw Damaged();
            }

            return new AdmissionState(now, 1, 0, [new Range(1, 1, now, retention, 0)]);
        }

        return Read(head.AdmissionState.Span).Advance(now, retention);
    }

    // The state at the floor given: due generations rotate, and the generations at the front of each range that no longer
    // admit and whose window and promises have passed go, except every generation from the pinned one on, the oldest of
    // an attempt still active, in every range: each active attempt is at or above it, so its admission finds its range
    // (Admit). A range never takes back a generation it has let go.
    public AdmissionState Advance(long now, long retention, long pinned = long.MaxValue)
    {
        var floor = Math.Max(Floor, now);
        var current = _ranges[^1];
        var currentStart = current.StartOf(current.Last);
        var periods = (floor - currentStart) / Period;
        if (periods == 0 && retention == current.Retention)
        {
            return new AdmissionState(floor, _firstOpen, Retired, (Range[])_ranges.Clone());
        }

        var changed = retention != current.Retention;
        var generation = checked(current.Last + Math.Max(1L, periods));
        var start = changed ? floor : currentStart + (periods * Period);
        var firstOpen = changed ? generation : generation - 1;
        var ranges = new List<Range>();
        foreach (var range in _ranges)
        {
            var kept = floor - range.Start - Math.Max(range.Retention, range.Promise);
            var first = kept < 0 ? range.First : Math.Min(range.First + (kept / Period) + 1, firstOpen);
            if (pinned < first)
            {
                first = Math.Max(pinned, range.First);
            }

            if (first <= range.Last)
            {
                ranges.Add(range with { First = first, Start = range.StartOf(first) });
            }
        }

        if (changed)
        {
            ranges.Add(new Range(generation, generation, start, retention, 0));
        }
        else if (ranges.Count > 0 && ranges[^1].Last == current.Last)
        {
            ranges[^1] = ranges[^1] with { Last = generation };
        }
        else
        {
            ranges.Add(new Range(firstOpen, generation, start - Period, retention, 0));
        }

        return new AdmissionState(floor, firstOpen, Retired, ranges.ToArray());
    }

    // Marks the generations through the one given retired; only at most Retirable.
    public AdmissionState Retire(long through) =>
        new(Floor, _firstOpen, Math.Max(Retired, through), (Range[])_ranges.Clone());

    // For an active attempt, whose generation the state keeps (Advance): a turn reads the pin under the write lock, under
    // which a new ID is made and its attempt registered in one step (DurableStore.Candidate). Should a generation still
    // be missing, as a UTC clock set back between the two could make it, the write is refused as expired, never a fault
    // of the store, and has not executed.
    public LatticePersistenceAdmission Admit(OperationIdentity operation)
    {
        var generation = operation.Id.Generation;
        var index = IndexOf(generation);
        if (index < 0)
        {
            throw OperationReceipts.Expired(operation.Id);
        }

        ref var range = ref _ranges[index];
        var admitted = new DateTimeOffset(Floor, TimeSpan.Zero);
        var expires = admitted.AddTicks(range.Retention);
        range = range with { Promise = Math.Max(range.Promise, expires.UtcTicks - range.StartOf(generation)) };
        return new LatticePersistenceAdmission(operation.Id, operation.Fingerprint, admitted, expires);
    }

    public byte[] Encode()
    {
        var data = new byte[checked(HeaderSize + (_ranges.Length * RangeSize) + DigestSize)];
        BinaryPrimitives.WriteInt32LittleEndian(data, Version);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(4), Floor);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(12), _firstOpen);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(20), Retired);
        var row = data.AsSpan(HeaderSize);
        foreach (var range in _ranges)
        {
            BinaryPrimitives.WriteInt64LittleEndian(row, range.First);
            BinaryPrimitives.WriteInt64LittleEndian(row[8..], range.Last);
            BinaryPrimitives.WriteInt64LittleEndian(row[16..], range.Start);
            BinaryPrimitives.WriteInt64LittleEndian(row[24..], range.Retention);
            BinaryPrimitives.WriteInt64LittleEndian(row[32..], range.Promise);
            row = row[RangeSize..];
        }

        SHA256.HashData(data.AsSpan(..^DigestSize), row);
        return data;
    }

    private static AdmissionState Read(ReadOnlySpan<byte> data)
    {
        var length = data.Length - HeaderSize - DigestSize;
        if (length < RangeSize || length % RangeSize != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(data) != Version ||
            !data[^DigestSize..].SequenceEqual(SHA256.HashData(data[..^DigestSize])))
        {
            throw Damaged();
        }

        var floor = BinaryPrimitives.ReadInt64LittleEndian(data[4..]);
        var firstOpen = BinaryPrimitives.ReadInt64LittleEndian(data[12..]);
        var retired = BinaryPrimitives.ReadInt64LittleEndian(data[20..]);
        if (floor < 0 || floor > DateTimeOffset.MaxValue.UtcTicks || firstOpen <= 0 || retired < 0)
        {
            throw Damaged();
        }

        var ranges = new Range[length / RangeSize];
        var rows = data[HeaderSize..];
        var last = retired;
        foreach (ref var range in ranges.AsSpan())
        {
            range = new Range(BinaryPrimitives.ReadInt64LittleEndian(rows),
                BinaryPrimitives.ReadInt64LittleEndian(rows[8..]),
                BinaryPrimitives.ReadInt64LittleEndian(rows[16..]),
                BinaryPrimitives.ReadInt64LittleEndian(rows[24..]),
                BinaryPrimitives.ReadInt64LittleEndian(rows[32..]));
            if (range.First <= last || range.Last < range.First || range.Start < 0 || range.Start > floor ||
                range.Last - range.First > (floor - range.Start) / Period ||
                !LatticeDatabaseOptions.IsFiniteTimeout(TimeSpan.FromTicks(range.Retention)) ||
                range.Promise < 0 || range.Promise > DateTimeOffset.MaxValue.UtcTicks)
            {
                throw Damaged();
            }

            last = range.Last;
            rows = rows[RangeSize..];
        }

        if (last != firstOpen && (last - 1 != firstOpen || ranges[^1].First > firstOpen))
        {
            throw Damaged();
        }

        return new AdmissionState(floor, firstOpen, retired, ranges);
    }

    private static LatticeException Damaged() =>
        new(LatticeErrorEnum.Unavailable, "The durable admission state is missing or damaged.");
}
