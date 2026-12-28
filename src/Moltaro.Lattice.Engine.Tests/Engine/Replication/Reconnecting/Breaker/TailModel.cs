using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// The tail of the children beside a plain list of what it has to hold, driven by random steps under a controlled clock.
// The list follows the rules of docs/design/milestone-1-engine-contract.md, "The tail of the children", with no care for
// speed: every change published, and one place for each child and each claim. A child that needs the database loads it: it
// is given its base, then builds with what it was sent, and first confirms the position its load ends at or a later one.
internal sealed class TailModel
{
    private const int Children = 5;

    private static readonly TimeSpan PeerTimeout = TimeSpan.FromMilliseconds(100);

    private readonly ControlledTime _time = new();

    private readonly Random _random;

    private readonly int _largest;

    // The length of every change is a multiple of it, so that the kept ones often come to the limit exactly.
    private readonly int _unit;

    private readonly long _limit;

    private readonly DeliveryTail _tail;

    private readonly List<Change> _changes = [];

    private readonly List<Place> _places = [];

    private readonly Child[] _children = [.. Enumerable.Range(0, Children).Select(_ => new Child())];

    private long _now;

    private string _step = "";

    public TailModel(int seed)
    {
        _random = new Random(seed);
        _largest = _random.Next(2) == 0 ? 400 : (int)(2.5 * DeliveryTail.BlockSize);
        _unit = _random.Next(2) == 0 ? 1 : _largest / 4;
        _limit = _random.Next(3) switch { 0 => long.MaxValue, 1 => 4 * _largest, _ => 20 * _largest };
        if (_unit > 1 && _random.Next(2) == 0)
        {
            _limit--;
        }

        _tail = new DeliveryTail(_limit, PeerTimeout, new Lock(), _time);
    }

    public int Resumed { get; private set; }

    public int Refused { get; private set; }

    public int Revoked { get; private set; }

    public int Loaded { get; private set; }

    public int LostInBase { get; private set; }

    public int LostInBuild { get; private set; }

    public int RevokedLoads { get; private set; }

    // How often what is kept beyond the largest change came to the limit exactly, for a child that loads.
    public int AtTheLimit { get; private set; }

    private ulong Published => (ulong)_changes.Count;

    public void Run(int steps)
    {
        for (var step = 0; step < steps; step++)
        {
            var child = _children[_random.Next(Children)];
            switch (_random.Next(15))
            {
                case 0 or 1 or 2:
                    Append();
                    break;
                case 3:
                    Pass(TimeSpan.FromMilliseconds(_random.Next(1, 45)));
                    break;
                case 4 or 5:
                    Send(child);
                    break;
                case 6 or 7:
                    Acknowledge(child);
                    break;
                case 8:
                    Leave(child, inOrder: _random.Next(8) == 0);
                    break;
                case 9:
                    Pause(child);
                    break;
                case 10 or 11:
                    EndBase(child);
                    break;
                case 12:
                    PassToTheTick();
                    break;
                default:
                    Return(child);
                    break;
            }

            Expect($"step {step}, {_step}");
        }

        lock (_tail.Writes)
        {
            foreach (var child in _children)
            {
                if (child.Place is { } place)
                {
                    _tail.Unsubscribe(place.Cursor);
                }
            }

            _tail.DropClaims();
        }

        Assert.Equal((0, 0, 0L, 0L, 0L, 0), (_tail.CursorCount, _tail.ActiveCaptures, _tail.PendingBytes, _tail.MetadataCapacityBytes, _tail.CapacityBytes, _time.LiveTimers));
    }

    private void Append()
    {
        var effects = _unit == 1 ? _random.Next(1, _largest) : (_unit * _random.Next(1, 5)) - 20;
        _step = $"a change of {effects} bytes";
        _changes.Add(new Change(effects + 20, _now));
        if (!_tail.Retains)
        {
            return;
        }

        lock (_tail.Writes)
        {
            DeliveryTransactions.Append(_tail, Published, effects);
        }

        Enforce();
    }

    private void Pass(TimeSpan time)
    {
        _step = $"{time.TotalMilliseconds} ms";
        _now += time.Ticks;
        _time.Advance(time);
        if (_random.Next(3) == 0)
        {
            MeetBeforeTheTimer();
        }

        _time.DeliverDueTimers();
        Enforce();
    }

    // The timer is late, and a send or a confirmation of a child comes first: it finds what the clock says.
    private void MeetBeforeTheTimer()
    {
        var served = _children.Where(child => child.Place is { Capturing: false }).ToArray();
        if (served.Length == 0)
        {
            return;
        }

        var child = served[_random.Next(served.Length)];
        var place = child.Place!;
        Enforce();
        var stays = child.Place is not null;
        if (place.Loading || _random.Next(2) == 0)
        {
            _step += " and a send before the timer";
            var failure = Record.Exception(() => _tail.EnsureCanSend(place.Cursor));
            Assert.True(stays ? failure is null : failure is IOException, $"{_step}: the send of a child that is {(stays ? "" : "not ")}to stay ended with {failure?.Message ?? "no failure"}.");
            return;
        }

        _step += " and a confirmation before the timer";
        lock (_tail.Writes)
        {
            Assert.True(stays == _tail.Acknowledge(place.Cursor, place.Acknowledged), $"{_step}: the confirmation of a child that is {(stays ? "" : "not ")}to stay.");
        }
    }

    // The place whose age is up first is there a tick before, and gone at that tick. A timer that woke for an earlier age
    // comes again after a millisecond at the earliest.
    private void PassToTheTick()
    {
        _step = "nothing";
        if (_places.Min(AgeCountsFrom) is not { } first)
        {
            return;
        }

        var left = first + PeerTimeout.Ticks - _now;
        _step = $"{left} ticks, all but one of them first";
        PassExactly(left - 1);
        Expect(_step);
        PassExactly(1);
        if (_places.Count != _tail.CursorCount)
        {
            PassExactly(TimeSpan.TicksPerMillisecond);
        }
    }

    private void PassExactly(long ticks)
    {
        _now += ticks;
        _time.Advance(TimeSpan.FromTicks(ticks));
        _time.DeliverDueTimers();
        Enforce();
    }

    // The child has been sent its base, and everything published until now has to reach it before it is Ready.
    private void EndBase(Child child)
    {
        _step = "the end of a base";
        if (child.Place is not { Capturing: true } place)
        {
            return;
        }

        lock (_tail.Writes)
        {
            _tail.EndCapture(place.Cursor);
        }

        place.Capturing = false;
        place.Readiness = Published;
    }

    // Some whole transactions, and at times a part of the next one, which the child never has.
    private void Send(Child child)
    {
        _step = "a send";
        if (child.Place is not { Capturing: false } place)
        {
            return;
        }

        var reader = new DeliveryReader(place.Cursor);
        for (var count = _random.Next(1, 6); count > 0 && !child.Torn; count--)
        {
            lock (place.Cursor.Gate)
            {
                if (!_tail.HasTransaction(place.Cursor))
                {
                    break;
                }

                var (sequence, length) = reader.Transaction();
                Assert.Equal((place.Sent + 1, _changes[(int)place.Sent].Length), (sequence, length));
                child.Torn = _random.Next(10) == 0;
                for (var left = child.Torn ? _random.Next(1, (int)length) : length; left > 0;)
                {
                    Assert.True(reader.HasBytes());
                    left -= reader.Take(left).Length;
                }

                if (!child.Torn)
                {
                    place.Cursor.Sent = ++place.Sent;
                }
            }
        }

        child.Applied += (ulong)_random.NextInt64(0, (long)(place.Sent - child.Applied) + 1);
    }

    private void Acknowledge(Child child)
    {
        _step = "a confirmation";
        if (child.Place is not { Capturing: false } place || child.Applied < place.Readiness)
        {
            return;
        }

        // An older one than the last the child could send, too: the newer one is on its way.
        var lowest = Math.Max(place.Acknowledged, place.Readiness);
        var applied = lowest + (ulong)_random.NextInt64(0, (long)(child.Applied - lowest) + 1);
        lock (_tail.Writes)
        {
            Assert.True(_tail.Acknowledge(place.Cursor, applied), $"The confirmation of {applied} was refused: {place.Cursor.Acknowledged} was confirmed, {place.Cursor.Sent} sent, the place is {(place.Cursor.Block is null ? "revoked" : "held")}.");
        }

        place.Acknowledged = applied;
        if (place.Loading)
        {
            place.Loading = false;
            place.CountsFrom = _now;
            Loaded++;
        }

        Enforce();
    }

    private void Leave(Child child, bool inOrder)
    {
        _step = inOrder ? "a close" : "a loss";
        if (child.Place is not { } place)
        {
            return;
        }

        lock (_tail.Writes)
        {
            if (inOrder)
            {
                _tail.Unsubscribe(place.Cursor);
            }
            else
            {
                _tail.Leave(place.Cursor, child.Instance);
            }
        }

        Forget(child);
        EndPause(place);
        if (inOrder || place.Capturing)
        {
            // What was not sent its whole base has nothing to come back with.
            LostInBase += place.Capturing ? 1 : 0;
            _places.Remove(place);
            return;
        }

        // The one claim of the instance.
        _places.RemoveAll(other => other.Child == child && other.LostAt is not null);
        if (place.Loading)
        {
            place.Loading = false;
            place.CountsFrom = _now;
            LostInBuild++;
        }

        place.LostAt = _now;
    }

    // The child has no place any more. One that has not applied what its load ends with has no database.
    private static void Forget(Child child)
    {
        child.HasNothing = child.Place!.Capturing || child.Applied < child.Place.Readiness;
        child.Place = null;
        child.Torn = false;
    }

    private void Pause(Child child)
    {
        _step = "a pause of the reading, or its end";

        // A child that loads sends nothing for which the master would stop reading.
        if (child.Place is not { Loading: false } place)
        {
            return;
        }

        if (place.UnreadSince is null)
        {
            _tail.StopReading(place.Cursor);
            place.UnreadSince = _now;
        }
        else
        {
            _tail.ReadOn(place.Cursor);
            EndPause(place);
        }
    }

    // A child without a connection comes back, and loads when it cannot go on or has nothing.
    private void Return(Child child)
    {
        if (child.Place is not null)
        {
            _step = "nothing";
            return;
        }

        if (child.HasNothing)
        {
            _step = "a load";
            Load(child);
            return;
        }

        Enforce();
        var holds = child.Applied == Published || (_places.Count > 0 && child.Applied >= _places.Min(place => place.Acknowledged));
        _step = $"a return at {child.Applied} of {Published}";
        DeliveryCursor? cursor;
        lock (_tail.Writes)
        {
            cursor = _tail.Resume(child.Instance, child.Applied, Published, () => { });
        }

        Assert.True(holds == cursor is not null, $"{_step}: the tail {(holds ? "refused a child whose next change it held" : "took a child whose next change it did not hold")}.");
        if (cursor is null)
        {
            Refused++;
            Load(child);
            return;
        }

        Resumed++;
        var claim = _places.SingleOrDefault(other => other.Child == child);
        if (claim is not null)
        {
            _places.Remove(claim);
        }

        child.Place = new Place { Child = child, Cursor = cursor, Acknowledged = child.Applied, Sent = child.Applied, CountsFrom = claim?.CountsFrom ?? _now };
        _places.Add(child.Place);
    }

    // The base begins. A claim the instance has stays beside it.
    private void Load(Child child)
    {
        DeliveryCursor cursor;
        lock (_tail.Writes)
        {
            cursor = _tail.Subscribe(Published, () => { });
            cursor.Loading = true;
        }

        child.HasNothing = false;
        child.Applied = Published;
        child.Place = new Place { Child = child, Cursor = cursor, Acknowledged = Published, Sent = Published, Capturing = true, Loading = true };
        _places.Add(child.Place);
    }

    private void Enforce()
    {
        // The lowest go while the changes kept, less the largest, are above the limit; then every one of age.
        while (_places.Count > 0)
        {
            var lowest = _places.Min(place => place.Acknowledged);
            var kept = _changes.Skip((int)lowest).Select(change => change.Length).ToArray();
            if (kept.Length == 0 || kept.Sum() - kept.Max() <= _limit)
            {
                AtTheLimit += kept.Length > 0 && kept.Sum() - kept.Max() == _limit && _places.Any(place => place.Loading && place.Acknowledged == lowest) ? 1 : 0;
                break;
            }

            Revoke(place => place.Acknowledged == lowest);
        }

        Revoke(place => AgeCountsFrom(place) is { } start && _now - start >= PeerTimeout.Ticks);
    }

    private void Revoke(Predicate<Place> which)
    {
        foreach (var child in _children)
        {
            if (child.Place is { } place && which(place))
            {
                RevokedLoads += place.Loading ? 1 : 0;
                Forget(child);
            }
        }

        Revoked += _places.RemoveAll(which);
    }

    private long? AgeCountsFrom(Place place) =>
        place.Loading || place.UnreadSince is not null ? null
        : place.Acknowledged < Published ? Math.Max(place.CountsFrom, _changes[(int)place.Acknowledged].At)
        : place.LostAt;

    private void EndPause(Place place)
    {
        if (place.UnreadSince is not { } since)
        {
            return;
        }

        place.UnreadSince = null;
        if (AgeCountsFrom(place) is { } start)
        {
            place.CountsFrom = start < since ? start + (_now - since) : _now;
        }
    }

    private void Expect(string at)
    {
        var lowest = _places.Count == 0 ? Published : _places.Min(place => place.Acknowledged);
        Assert.True(_places.Count == _tail.CursorCount && _places.Count(place => place.LostAt is not null) == _tail.ClaimCount,
            $"{at}: {_places.Count} places with {_places.Count(place => place.LostAt is not null)} claims expected, {_tail.CursorCount} with {_tail.ClaimCount} kept.");
        Assert.True(_changes.Skip((int)lowest).Sum(change => change.Length) == _tail.PendingBytes, $"{at}: {_tail.PendingBytes} bytes kept.");
        foreach (var child in _children)
        {
            Assert.True(child.Place is not { } place || (place.Cursor.Block is not null && place.Cursor.Acknowledged == place.Acknowledged), $"{at}: a child was revoked that was not to be.");
        }

        // Each cursor kept is one of the list, as the counts are equal; a revoked one cannot send.
        Assert.True(_tail.ActiveCaptures == _places.Count(place => place.Capturing), $"{at}: {_tail.ActiveCaptures} bases are being sent.");
    }

    private readonly record struct Change(long Length, long At);

    // What a child has, and its place while it is connected.
    private sealed class Child
    {
        public Guid Instance { get; } = Guid.NewGuid();

        public ulong Applied { get; set; }

        // Whether it was lost before it had a whole load.
        public bool HasNothing { get; set; }

        // Whether a part of a transaction was read, so that the sender cannot go on in this probe.
        public bool Torn { get; set; }

        public Place? Place { get; set; }
    }

    private sealed class Place
    {
        // Whose place it is, connected or not.
        public required Child Child { get; init; }

        public DeliveryCursor Cursor { get; set; } = null!;

        public ulong Acknowledged { get; set; }

        public ulong Sent { get; set; }

        // Whether the child is still sent the base of its load.
        public bool Capturing { get; set; }

        // Whether it has not said yet that it is Ready with its load.
        public bool Loading { get; set; }

        // The last change it has to have before it is.
        public ulong Readiness { get; set; }

        public long CountsFrom { get; set; } = long.MinValue;

        public long? UnreadSince { get; set; }

        public long? LostAt { get; set; }
    }
}
