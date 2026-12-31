using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker.RelaySchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker;

// One thread that reads the owners of the slots on one node by every form of the read, and holds each answer against the owners
// at the positions from the one the node had before the read to the one it had after it.
internal sealed class RelayReader
{
    public static readonly string[] Forms =
    [
        "Get", "TryGet", "TryGet with revision", "TryView", "TryView with state",
        "Get by name", "TryGet by name", "TryGet with revision by name", "TryView by name", "TryView with state by name",
    ];

    private readonly RelayCourse _course;

    private readonly EngineDatabase _node;

    private readonly RelayWriter _writer;

    private readonly SlotOwners _owners;

    // The slots that begin a leaf, each with its index: a read by it meets a late owner in the second leaf it reads.
    private readonly HashSet<(string Index, long Slot)> _borders;

    private readonly bool _search;

    private readonly Random _random;

    private readonly (string Index, ILatticeIndex<Relay> Typed, ILatticeIndex<LatticeRecord> Named, IndexKey[] Keys, IndexKey[] Others)[] _indexes;

    public RelayReader(RelayCourse course, EngineDatabase node, RelayWriter writer, HashSet<(string Index, long Slot)> borders, int seed, bool search = false)
    {
        _course = course;
        _node = node;
        _writer = writer;
        _owners = writer.Owners;
        _borders = borders;
        _random = new Random(seed);
        _search = search;
        _indexes = [Of(RelayCourse.BySlot), Of(RelayCourse.ByLabel)];

        (string, ILatticeIndex<Relay>, ILatticeIndex<LatticeRecord>, IndexKey[], IndexKey[]) Of(string index) => (
            index,
            node.Set<Relay>().Index(index),
            node.Set("Relay").Index(index),
            [.. _owners.Slots.Select(slot => course.KeyOf(index, slot))],
            [.. _owners.Slots.Select(slot => course.KeyOf(index, slot, other: true))]);
    }

    public long Reads { get; private set; }

    // Reads during which the slot went from one relay to another.
    public long Raced { get; private set; }

    // Reads that crossed from a leaf to the next one, or would have, and during which the owner went from one to the other.
    public long RacedAcross { get; private set; }

    public long FoundBefore { get; private set; }

    public long FoundAfter { get; private set; }

    // The most positions the node passed during one read.
    public long Longest { get; private set; }

    public long Absent { get; private set; }

    // Only of a reader that searches: how often it was told that a slot had no owner which always had one.
    public long Missed { get; private set; }

    public string Name => $"{_course.NameOf(_node)}, {(_search ? "search" : "reads")}";

    public void Read()
    {
        var slot = _random.Next(4) == 0 ? _random.Next(_owners.Slots.Count) : _writer.Focus;
        var (index, typed, named, keys, others) = _indexes[_random.Next(2)];
        var key = _random.Next(2) == 0 ? keys[slot] : others[slot];
        var form = _search ? "Find" : Forms[_random.Next(Forms.Length)];

        var before = (long)_node.Position.Sequence;
        var answer = _search ? Search(typed, key) : Read(form, typed, named, key, slot);
        var after = (long)_node.Position.Sequence;

        Count(slot, _borders.Contains((index, _owners.Slots[slot])), answer, before, after);

        if (_owners.Had(slot, answer, before, after))
        {
            return;
        }

        if (_search && answer.Id == 0)
        {
            Missed++;
            return;
        }

        Assert.Fail($"{form} by {index} on the {_course.NameOf(_node)} answered {answer} for slot {_owners.Slots[slot]}, between position {before} and position {after} of the node. "
            + $"The slot had {_owners.Describe(slot, before, after)}. The writer was at {_course.Master.Position.Sequence}.");
    }

    private void Count(int slot, bool isBorder, SlotOwner answer, long before, long after)
    {
        var (first, last) = (_owners.At(slot, before).Id, _owners.At(slot, after).Id);
        Reads++;
        Raced += first != last ? 1 : 0;
        RacedAcross += isBorder && first != 0 && last != 0 && IsBefore(first) != IsBefore(last) ? 1 : 0;
        Absent += answer.Id == 0 ? 1 : 0;
        FoundBefore += isBorder && answer.Id != 0 && IsBefore(answer.Id) ? 1 : 0;
        FoundAfter += isBorder && answer.Id != 0 && !IsBefore(answer.Id) ? 1 : 0;
        Longest = Math.Max(Longest, after - before);
    }

    private static bool IsBefore(long id) => id <= RelayCourse.Early[^1];

    private static SlotOwner Search(ILatticeIndex<Relay> index, IndexKey key) =>
        index.Find(key).FirstOrDefault() is { } relay ? new SlotOwner(relay.Id, relay.Turn) : default;

    private SlotOwner Read(string form, ILatticeIndex<Relay> typed, ILatticeIndex<LatticeRecord> named, IndexKey key, int slot)
    {
        LatticeRevision? revision = null;
        LatticeRevision given;
        (long Id, long Slot, long Turn) found = default;

        switch (form)
        {
            case "Get":
                found = Of(typed.Get(key));
                break;

            case "TryGet":
                found = typed.TryGet(key, out var entity) ? Of(entity) : default;
                break;

            case "TryGet with revision":
                found = typed.TryGet(key, out entity, out given) ? Of(entity) : default;
                revision = given;
                break;

            case "TryView":
                typed.TryView(key, static (RelayView view) => (view.Id, view.Slot, view.Turn), out found);
                break;

            case "TryView with state":
                typed.TryView(key, this, static (RelayView view, RelayReader _) => (view.Id, view.Slot, view.Turn), out found);
                break;

            case "Get by name":
                found = Of(named.Get(key));
                break;

            case "TryGet by name":
                found = named.TryGet(key, out var record) ? Of(record) : default;
                break;

            case "TryGet with revision by name":
                found = named.TryGet(key, out record, out given) ? Of(record) : default;
                revision = given;
                break;

            case "TryView by name":
                named.TryView(key, static (LatticeRecordView view) => Of(view), out var viewed);
                (found, revision) = viewed;
                break;

            case "TryView with state by name":
                named.TryView(key, this, static (LatticeRecordView view, RelayReader _) => Of(view), out viewed);
                (found, revision) = viewed;
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(form), form, "No such form of the read.");
        }

        Check(form, slot, found, revision);

        return new SlotOwner(found.Id, found.Turn);
    }

    // What an answer says of itself: the slot asked for, and the revision of the state it shows.
    private void Check(string form, int slot, (long Id, long Slot, long Turn) found, LatticeRevision? revision)
    {
        if (found.Id != 0 && found.Slot != _owners.Slots[slot])
        {
            Assert.Fail($"{form} on the {_course.NameOf(_node)} found relay {found.Id} of slot {found.Slot} and turn {found.Turn} at the slot {_owners.Slots[slot]}, the node at {_node.Position.Sequence}.");
        }

        var expected = found.Id == 0 ? default : RevisionOf(found.Turn, _node.Position);

        if (revision is { } given && given != expected)
        {
            Assert.Fail($"{form} on the {_course.NameOf(_node)} gave relay {found.Id} of turn {found.Turn} the revision {given} and not {expected}, the node at {_node.Position.Sequence}.");
        }
    }

    private static (long Id, long Slot, long Turn) Of(Relay? relay) =>
        relay is null ? default : (relay.Id, relay.Slot, relay.Turn);

    private static (long Id, long Slot, long Turn) Of(LatticeRecord? record) =>
        record is null ? default : (record.Get<long>("Id"), record.Get<long>("Slot"), record.Get<long>("Turn"));

    private static ((long Id, long Slot, long Turn) Relay, LatticeRevision Revision) Of(LatticeRecordView view) =>
        ((view["Id"].Get<long>(), view["Slot"].Get<long>(), view["Turn"].Get<long>()), view.Revision);
}
