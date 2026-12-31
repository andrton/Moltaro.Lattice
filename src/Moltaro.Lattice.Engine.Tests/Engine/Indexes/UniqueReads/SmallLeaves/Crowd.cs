using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves.LeafSchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// The one writer of the berths, a few dozen entities on a few dozen numbers. Each batch it draws hands on or frees the number
// in focus, or changes what lies about it, so that its leaf and those beside it split, merge, leave the tree or are written
// back, or writes into other leaves only. It writes down who has every number before it submits the batch (SlotOwners).
internal sealed class Crowd
{
    public const int Numbers = 48;

    private const int Ids = 40;

    private const int Few = 5;

    private const int Many = 34;

    private readonly EngineDatabase _master;

    private readonly Random _random;

    // The number each berth has and the berth each number has, 0 for none, as the batch in hand leaves them.
    private readonly long[] _numberOf = new long[Ids + 1];

    private readonly long[] _idOf = new long[Numbers + 1];

    private readonly long[] _turnOf = new long[Ids + 1];

    private readonly bool[] _isStored = new bool[Ids + 1];

    private readonly SlotOwner[] _owners = new SlotOwner[Numbers];

    private readonly SortedSet<long> _changed = [];

    // What the next batch that writes back returns, and to which number.
    private (long Id, long Number) _away;

    private long _focus = 1;

    public Crowd(EngineDatabase master, Random random, int writes)
    {
        _master = master;
        _random = random;
        Sequence = (long)master.Position.Sequence;
        Owners = new SlotOwners([.. Enumerable.Range(1, Numbers).Select(number => (long)number)], Sequence, writes + 1);
        Owners.WriteDown(Sequence, _owners);
    }

    public SlotOwners Owners { get; }

    // The number the writes gather about. The readers of a run read it too.
    public long Focus
    {
        get => Volatile.Read(ref _focus);
        private set => Volatile.Write(ref _focus, value);
    }

    // The position of the last batch submitted.
    public long Sequence { get; private set; }

    public string LastWrite { get; private set; } = "";

    public static int PlaceOf(long number) => (int)number - 1;

    // Draws the next number in focus: more often than not a separator in the tree of the node, so that a read of it goes over
    // two leaves.
    public void MoveFocus(EngineDatabase node)
    {
        var separators = TreeOf(node).Separators;
        Focus = separators.Count > 0 && _random.Next(5) > 0 ? separators[_random.Next(separators.Count)] : _random.Next(1, Numbers + 1);
    }

    // Commits one batch, on a master that nothing else writes.
    public async Task WriteAsync()
    {
        var present = _numberOf.Count(number => number != 0);

        if (present < Few)
        {
            Fill(_random.Next(2) == 0 ? 1 : -1);
        }
        else if (present > Many)
        {
            Thin(_random.Next(2) == 0 ? 1 : -1, 8);
        }
        else
        {
            Draw();
        }

        if (!_changed.Any(id => _isStored[id] || _numberOf[id] != 0))
        {
            Put(AnyOf(_ => true), Focus);
        }

        await SubmitAsync();
    }

    private void Draw()
    {
        // The end of the index falls away more often than its start, so that the leaf before the focus is the last one at times.
        var side = _random.Next(3) == 0 ? -1 : 1;

        switch (_random.Next(15))
        {
            case 0 or 1 or 2 or 3:
                HandOn();
                break;

            case 4 or 5:
                Free(_idOf[Focus]);
                break;

            case 6:
                Neighbour();
                break;

            case 7:
                Thin(side, _random.Next(1, 7));
                break;

            case 8:
                Fill(side);
                break;

            case 9:
                Thin(side, Numbers);
                break;

            case 10:
                WriteBack();
                break;

            case 11:
                Again();
                break;

            default:
                Elsewhere();
                break;
        }
    }

    // The number in focus goes to another berth, a new one perhaps. The one that had it goes to the number of that other one,
    // to a free number or for good.
    private void HandOn()
    {
        var owner = _idOf[Focus];
        var next = AnyOf(berth => berth != owner);
        var left = _numberOf[next];
        Put(next, Focus);

        if (owner == 0)
        {
            return;
        }

        if (left != 0 && _random.Next(3) == 0)
        {
            Put(owner, left);
        }
        else
        {
            Free(owner);
        }
    }

    private void Free(long id)
    {
        if (id == 0)
        {
            HandOn();
            return;
        }

        var isNear = _random.Next(2) == 0;
        var number = _random.Next(3) == 0 ? 0 : FreeNumber(free => !isNear || IsBeside(free));

        if (number == 0)
        {
            Leave(id);
        }
        else
        {
            Put(id, number);
        }
    }

    // One berth beside the focus goes, moves or comes.
    private void Neighbour()
    {
        var number = FreeNumber(IsBeside);
        var id = _random.Next(3) == 0 ? AnyOf(berth => _numberOf[berth] == 0) : AnyOf(berth => _numberOf[berth] != 0 && IsBeside(_numberOf[berth]));

        if (number == 0 || (_numberOf[id] != 0 && _random.Next(2) == 0))
        {
            Leave(id);
        }
        else
        {
            Put(id, number);
        }
    }

    // The nearest berths on one side of the focus go, as many as given.
    private void Thin(int side, int count)
    {
        for (var number = Focus + side; number is >= 1 and <= Numbers && count > 0; number += side)
        {
            if (_idOf[number] is var id and not 0)
            {
                Leave(id);
                count--;
            }
        }
    }

    // New berths take the free numbers on one side of the focus, one after another away from it or towards it.
    private void Fill(int side)
    {
        var numbers = Enumerable.Range(1, 12)
            .Select(step => Focus + (side * step))
            .Where(number => number is >= 1 and <= Numbers && _idOf[number] == 0)
            .Take(_random.Next(2, 8))
            .ToList();

        if (_random.Next(2) == 0)
        {
            numbers.Reverse();
        }

        foreach (var number in numbers)
        {
            if (Array.FindIndex(_numberOf, 1, taken => taken == 0) is var id and > 0)
            {
                Put(id, number);
            }
        }
    }

    // A neighbour goes to another number, and with the next batch of this kind back to its own: its leaf has the same entries
    // again and is another node.
    private void WriteBack()
    {
        if (_away.Id != 0 && _idOf[_away.Number] == 0 && _numberOf[_away.Id] != 0)
        {
            Put(_away.Id, _away.Number);
            _away = default;
            return;
        }

        var id = AnyOf(berth => _numberOf[berth] != 0 && _numberOf[berth] != Focus && IsBeside(_numberOf[berth]));
        var number = FreeNumber(IsBeside);

        if (_numberOf[id] != 0 && _numberOf[id] != Focus && number != 0)
        {
            _away = (id, _numberOf[id]);
            Put(id, number);
        }
    }

    // A berth is written as it is: no entry changes.
    private void Again()
    {
        var id = _idOf[Focus] != 0 && _random.Next(2) == 0 ? _idOf[Focus] : AnyOf(berth => _numberOf[berth] != 0);

        if (_numberOf[id] != 0)
        {
            _changed.Add(id);
        }
    }

    // A berth away from the focus comes, or goes to another number away from it: the leaves about the focus stay as they are.
    private void Elsewhere()
    {
        var id = AnyOf(berth => _numberOf[berth] == 0 || (_numberOf[berth] != Focus && !IsBeside(_numberOf[berth])));
        var number = FreeNumber(free => !IsBeside(free));

        if (number != 0)
        {
            Put(id, number);
        }
    }

    private bool IsBeside(long number) => Math.Abs(number - Focus) <= Few;

    // One of the free numbers asked for that is not the focus, or 0 when there is none.
    private long FreeNumber(Func<long, bool> isAskedFor)
    {
        var free = Enumerable.Range(1, Numbers).Where(number => number != Focus && _idOf[number] == 0 && isAskedFor(number)).ToArray();

        return free.Length == 0 ? 0 : free[_random.Next(free.Length)];
    }

    // One of the berths asked for, or any one when there is none.
    private long AnyOf(Func<long, bool> isAskedFor)
    {
        var ids = Enumerable.Range(1, Ids).Select(id => (long)id).Where(isAskedFor).ToArray();

        return ids.Length == 0 ? _random.Next(1, Ids + 1) : ids[_random.Next(ids.Length)];
    }

    private void Put(long id, long number)
    {
        Leave(id);

        // Who had the number and is not moved by this batch goes with it.
        if (_idOf[number] is var before and not 0)
        {
            Leave(before);
        }

        _numberOf[id] = number;
        _idOf[number] = id;
    }

    private void Leave(long id)
    {
        if (_numberOf[id] is var number and not 0)
        {
            _idOf[number] = 0;
            _numberOf[id] = 0;
        }

        _changed.Add(id);
    }

    private async Task SubmitAsync()
    {
        var members = _changed.Where(id => _isStored[id] || _numberOf[id] != 0).ToArray();
        _random.Shuffle(members);
        _changed.Clear();
        using var batch = _master.CreateWriteBatch();
        var told = new List<string>();

        for (var place = 0; place < members.Length; place++)
        {
            var id = members[place];
            var number = _numberOf[id];
            _turnOf[id] = SlotOwner.TurnOf(Sequence + 1, place, members.Length);
            told.Add(number == 0 ? $"{id} goes" : $"{(_isStored[id] ? "" : "new ")}{id} at {number}");

            if (number == 0)
            {
                batch.Delete<Berth, long>(id);
            }
            else if (_isStored[id])
            {
                batch.Replace(Of(id, number, _turnOf[id]));
            }
            else
            {
                batch.Insert(Of(id, number, _turnOf[id]));
            }

            _isStored[id] = number != 0;
        }

        for (var number = 1; number <= Numbers; number++)
        {
            _owners[PlaceOf(number)] = _idOf[number] == 0 ? default : new SlotOwner(_idOf[number], _turnOf[_idOf[number]]);
        }

        Sequence++;
        LastWrite = $"write {Sequence}: {string.Join(", ", told)}";
        Owners.WriteDown(Sequence, _owners);
        var result = await batch.CommitAsync();
        Assert.Equal(Sequence, (long)result.Position.Sequence);
    }
}
