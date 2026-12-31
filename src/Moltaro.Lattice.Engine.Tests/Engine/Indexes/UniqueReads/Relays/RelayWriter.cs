using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays.RelaySchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays;

// The one writer of a course. It hands the slots of the readers from relay to relay without a pause, one of them for a stretch
// of writes, and writes down who has each before it submits the write. The early relays are never deleted, so that their
// entries stay before the separators at the slots; the late ones may be.
internal sealed class RelayWriter
{
    private const int Stretch = 200;

    private const int MostWritesOfAMove = 2;

    private readonly RelayCourse _course;

    private readonly RelayMoveEnum[] _moves;

    private readonly Random _random;

    private readonly SlotOwner[] _owners;

    private readonly List<long> _waiting = [.. RelayCourse.Early, .. RelayCourse.Late];

    private readonly HashSet<long> _deleted = [];

    private readonly HashSet<long> _crowd = [];

    private readonly List<(long Id, long Slot, bool Upper)> _members = [];

    private readonly List<long> _deletes = [];

    private int _focus;

    public RelayWriter(RelayCourse course, IReadOnlyList<long> slots, RelayMoveEnum[] moves, int writes, int seed)
    {
        _course = course;
        _moves = moves;
        _random = new Random(seed);
        First = Sequence;
        Writes = writes;
        Owners = new SlotOwners(slots, First, writes + MostWritesOfAMove + 2);
        _owners = [.. slots.Select(OwnerOf)];
        Owners.WriteDown(First, _owners);
    }

    public SlotOwners Owners { get; }

    public long First { get; }

    public int Writes { get; }

    // The slot the writer hands on now.
    public int Focus => Volatile.Read(ref _focus);

    private long Sequence => (long)_course.Master.Position.Sequence;

    public async Task WriteAsync()
    {
        while (Sequence < First + Writes)
        {
            if ((Sequence - First) % Stretch == 0)
            {
                Volatile.Write(ref _focus, _random.Next(_owners.Length));
            }

            await MoveAsync(_moves[_random.Next(_moves.Length)], _focus);
        }
    }

    // Nobody has any of the slots after this, and their separators are as they were.
    public async Task LeaveAllAsync()
    {
        for (var slot = 0; slot < _owners.Length; slot++)
        {
            Leave(slot, mayDelete: false);
        }

        await SubmitAsync();
    }

    private async Task MoveAsync(RelayMoveEnum move, int slot)
    {
        switch (move)
        {
            case RelayMoveEnum.PassByReplacements or RelayMoveEnum.PassByDeleteAndInsert:
                var byDelete = move == RelayMoveEnum.PassByDeleteAndInsert;
                var next = TakeNext(slot, byDelete);
                Leave(slot, byDelete);
                Enter(slot, next);
                break;

            case RelayMoveEnum.Swap or RelayMoveEnum.Rotate:
                var count = move == RelayMoveEnum.Swap ? 2 : 3;
                var others = Enumerable.Range(0, _owners.Length).Where(other => other != slot).ToArray();
                _random.Shuffle(others);
                int[] places = [slot, .. others[..(count - 1)]];
                var ids = places.Select(place => _owners[place].Id).ToArray();

                for (var index = 0; index < count; index++)
                {
                    Enter(places[index], ids[(index + 1) % count]);
                }

                break;

            case RelayMoveEnum.LeaveFreeForOnePosition:
                var successor = TakeNext(slot, mayInsert: true);
                Leave(slot, mayDelete: true);
                await SubmitAsync();
                Enter(slot, successor);
                break;

            case RelayMoveEnum.Rewrite:
                Enter(slot, _owners[slot].Id);
                break;

            case RelayMoveEnum.Crowd:
                Crowd(slot);
                break;

            case RelayMoveEnum.ShiftNeighbour:
                // Farther from the slot than any relay that crowds it.
                var neighbour = Owners.Slots[slot] - 10;
                _members.Add((RelayCourse.StandingAt(neighbour), neighbour - (Sequence % 2 == 0 ? 0 : 5), false));
                break;

            case RelayMoveEnum.Unrelated:
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(move), move, "No such move.");
        }

        await SubmitAsync();
    }

    // A relay that waits or, where it may come by an insert, was deleted: of the other side of the separator where one is free.
    private long TakeNext(int slot, bool mayInsert)
    {
        var free = _waiting.Where(id => mayInsert || !_deleted.Contains(id)).ToList();
        var lateNow = _owners[slot].Id > RelayCourse.Early[^1];
        var ofTheOtherSide = free.Where(id => (id > RelayCourse.Early[^1]) != lateNow).ToList();
        var from = ofTheOtherSide.Count > 0 && _random.Next(4) > 0 ? ofTheOtherSide : free;
        var next = from[_random.Next(from.Count)];
        _waiting.Remove(next);

        return next;
    }

    private void Enter(int slot, long id)
    {
        _members.Add((id, Owners.Slots[slot], _random.Next(2) == 0));
        _owners[slot] = new SlotOwner(id, 0);
    }

    // The relay that stood at the slot when the course began goes for good, a late one may, and the others wait.
    private void Leave(int slot, bool mayDelete)
    {
        var id = _owners[slot].Id;
        _owners[slot] = default;

        if (id == 0)
        {
            return;
        }

        var stood = !RelayCourse.Early.Contains(id) && !RelayCourse.Late.Contains(id);

        if (!stood)
        {
            _waiting.Add(id);
        }

        if (stood || (mayDelete && RelayCourse.Late.Contains(id) && _random.Next(3) > 0))
        {
            _deletes.Add(id);
        }
        else
        {
            _members.Add((id, RelayCourse.WaitingSlot(id), _random.Next(2) == 0));
        }
    }

    private void Crowd(int slot)
    {
        var beside = Owners.Slots[slot] + (_random.Next(1, 10) * (_random.Next(2) == 0 ? 1 : -1));

        if (_crowd.Remove(beside))
        {
            _deletes.Add(beside);
        }
        else
        {
            _crowd.Add(beside);
            _members.Add((beside, beside, false));
            _deleted.Add(beside);
        }
    }

    private async Task SubmitAsync()
    {
        var sequence = Sequence + 1;
        using var batch = _course.Master.CreateWriteBatch();
        var count = _members.Count + _deletes.Count;
        var place = 0;
        var deletesFirst = _random.Next(2) == 0;

        if (deletesFirst)
        {
            Delete();
        }

        if (_random.Next(2) == 0)
        {
            _members.Reverse();
        }

        foreach (var (id, slot, upper) in _members)
        {
            var turn = SlotOwner.TurnOf(sequence, place++, count);
            var relay = _course.Of(id, slot, turn, upper);

            if (_deleted.Remove(id))
            {
                batch.Insert(relay);
            }
            else
            {
                batch.Replace(relay);
            }

            for (var read = 0; read < _owners.Length; read++)
            {
                if (_owners[read].Id == id)
                {
                    _owners[read] = new SlotOwner(id, turn);
                }
            }
        }

        if (!deletesFirst)
        {
            Delete();
        }

        if (count == 0)
        {
            batch.Upsert(new Noise { Id = 1, Turn = sequence });
        }

        _members.Clear();
        _deletes.Clear();
        Owners.WriteDown(sequence, _owners);
        var result = await batch.CommitAsync();
        Assert.Equal(sequence, (long)result.Position.Sequence);

        void Delete()
        {
            foreach (var id in _deletes)
            {
                batch.Delete<Relay, long>(id);
                _deleted.Add(id);
                place++;
            }
        }
    }

    private SlotOwner OwnerOf(long slot)
    {
        var relay = _course.Master.Set<Relay>().Get(RelayCourse.StandingAt(slot));
        Assert.NotNull(relay);
        Assert.Equal(slot, relay.Slot);

        return new SlotOwner(relay.Id, relay.Turn);
    }
}
