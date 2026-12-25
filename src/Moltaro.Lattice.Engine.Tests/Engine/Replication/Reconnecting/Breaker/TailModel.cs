using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// The tail of the children beside a plain list of what it has to hold, driven by random steps under a controlled clock.
// The list follows the rules of docs/design/milestone-1-engine-contract.md, "The tail of the children", with no care for
// speed: every change published, and one place for each child and each claim.
internal sealed class TailModel
{
    private const int Children = 5;

    private static readonly TimeSpan PeerTimeout = TimeSpan.FromMilliseconds(100);

    private readonly ControlledTime _time = new();

    private readonly Random _random;

    private readonly int _largest;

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
        _limit = _random.Next(3) switch { 0 => long.MaxValue, 1 => 4 * _largest, _ => 20 * _largest };
        _tail = new DeliveryTail(_limit, PeerTimeout, new Lock(), _time);
    }

    public int Resumed { get; private set; }

    public int Refused { get; private set; }

    public int Revoked { get; private set; }

    private ulong Published => (ulong)_changes.Count;

    public void Run(int steps)
    {
        for (var step = 0; step < steps; step++)
        {
            var child = _children[_random.Next(Children)];
            switch (_random.Next(12))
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
                default:
                    Return(child);
                    break;
            }

            // A child can come back to a change that is of age already, held for one that the master does not read.
            _time.DeliverDueTimers();
            Enforce();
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

        Assert.Equal((0, 0L, 0L, 0), (_tail.CursorCount, _tail.PendingBytes, _tail.CapacityBytes, _time.LiveTimers));
    }

    private void Append()
    {
        var effects = _random.Next(1, _largest);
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
        _time.DeliverDueTimers();
        Enforce();
    }

    // Some whole transactions, and at times a part of the next one, which the child never has.
    private void Send(Child child)
    {
        _step = "a send";
        if (child.Place is not { } place)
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
        if (child.Place is not { } place)
        {
            return;
        }

        // An older one than the last the child could send, too: the newer one is on its way.
        var applied = place.Acknowledged + (ulong)_random.NextInt64(0, (long)(child.Applied - place.Acknowledged) + 1);
        lock (_tail.Writes)
        {
            Assert.True(_tail.Acknowledge(place.Cursor, applied), $"The confirmation of {applied} was refused: {place.Cursor.Acknowledged} was confirmed, {place.Cursor.Sent} sent, the place is {(place.Cursor.Block is null ? "revoked" : "held")}.");
        }

        place.Acknowledged = applied;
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
                _tail.Leave(place.Cursor);
            }
        }

        child.Place = null;
        child.Torn = false;
        EndPause(place);
        if (inOrder)
        {
            _places.Remove(place);
        }
        else
        {
            place.LostAt = _now;
        }
    }

    private void Pause(Child child)
    {
        _step = "a pause of the reading, or its end";
        if (child.Place is not { } place)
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

    // A child without a connection comes back, and loads anew when it cannot go on.
    private void Return(Child child)
    {
        if (child.Place is not null)
        {
            _step = "nothing";
            return;
        }

        Enforce();
        var holds = child.Applied == Published || (_places.Count > 0 && child.Applied >= _places.Min(place => place.Acknowledged));
        _step = $"a return at {child.Applied} of {Published}";
        DeliveryCursor? cursor;
        lock (_tail.Writes)
        {
            cursor = _tail.Resume(child.Applied, Published, () => { });
        }

        Assert.True(holds == cursor is not null, $"{_step}: the tail {(holds ? "refused a child whose next change it held" : "took a child whose next change it did not hold")}.");
        var place = new Place { Acknowledged = child.Applied, Sent = child.Applied };
        if (cursor is null)
        {
            Refused++;
            child.Applied = Published;
            lock (_tail.Writes)
            {
                cursor = _tail.Subscribe(Published, () => { });
                _tail.EndCapture(cursor);
            }

            place = new Place { Acknowledged = Published, Sent = Published };
        }
        else
        {
            Resumed++;
            var taken = _places.Where(other => other.LostAt is not null && other.Acknowledged <= child.Applied).MaxBy(other => other.Acknowledged);
            if (taken is not null)
            {
                place.CountsFrom = taken.CountsFrom;
                _places.Remove(taken);
            }
        }

        place.Cursor = cursor;
        child.Place = place;
        _places.Add(place);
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
                child.Place = null;
                child.Torn = false;
            }
        }

        Revoked += _places.RemoveAll(which);
    }

    private long? AgeCountsFrom(Place place) =>
        place.UnreadSince is not null ? null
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
        Assert.True(_tail.ActiveCaptures == 0, at);
    }

    private readonly record struct Change(long Length, long At);

    // What a child has, and its place while it is connected.
    private sealed class Child
    {
        public ulong Applied { get; set; }

        // Whether a part of a transaction was read, so that the sender cannot go on in this probe.
        public bool Torn { get; set; }

        public Place? Place { get; set; }
    }

    private sealed class Place
    {
        public DeliveryCursor Cursor { get; set; } = null!;

        public ulong Acknowledged { get; set; }

        public ulong Sent { get; set; }

        public long CountsFrom { get; set; } = long.MinValue;

        public long? UnreadSince { get; set; }

        public long? LostAt { get; set; }
    }
}
