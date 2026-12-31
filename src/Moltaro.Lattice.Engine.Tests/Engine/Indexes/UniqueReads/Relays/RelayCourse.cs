using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays.RelaySchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays;

// A thousand relays that stand, each with a slot, and before and after them, by their root entries, those that run for one. The
// slots of the ones that stand were added in ascending order, so the first entry of a leaf is also its separator: where such a
// slot goes to one that runs, its entry lies in the leaf before the separator or in the one after it, by who has it. A slot
// that a relay has while it waits lies below them all. The child is opened while the master is empty and applies every write as
// a change, so both have one tree.
internal sealed class RelayCourse : IAsyncDisposable
{
    public const string BySlot = "BySlot";

    public const string ByLabel = "ByLabel";

    private const int Standing = 1_000;

    private const long FirstSlot = 1_000_000;

    private readonly int _labelLength;

    private RelayCourse(EngineDatabase master, EngineDatabase? child, int labelLength)
    {
        Master = master;
        Child = child;
        _labelLength = labelLength;
    }

    public EngineDatabase Master { get; }

    public EngineDatabase? Child { get; }

    public IEnumerable<EngineDatabase> Nodes => Child is null ? [Master] : [Master, Child];

    // The relays that run, waiting: the early ones have root entries before those that stand, the late ones after them.
    public static IReadOnlyList<long> Early { get; } = [1, 2, 3, 4, 5, 6];

    public static IReadOnlyList<long> Late { get; } = [900_001, 900_002, 900_003, 900_004, 900_005, 900_006];

    public static async Task<RelayCourse> OpenAsync(bool withChild, int labelLength)
    {
        var master = await ReplicationNodes.OpenMasterAsync(RelaySchema.Schema);
        EngineDatabase? child = null;

        try
        {
            child = withChild ? await ReplicationNodes.OpenChildAsync(master.ListenUri!) : null;
            var course = new RelayCourse(master, child, labelLength);

            await course.InsertAsync(Early.Select(id => (id, id)));

            foreach (var part in Enumerable.Range(1, Standing).Select(number => (StandingAt(FirstSlot + (10 * number)), FirstSlot + (10 * number))).Chunk(100))
            {
                await course.InsertAsync(part);
            }

            await course.InsertAsync(Late.Select(id => (id, id)));
            await course.FollowAsync();

            return course;
        }
        catch
        {
            if (child is not null)
            {
                await child.DisposeAsync();
            }

            await master.DisposeAsync();
            throw;
        }
    }

    // The relay that stands at the slot when the course is opened.
    public static long StandingAt(long slot) => 1_000 + ((slot - FirstSlot) / 10);

    // Every relay waits at a slot of its own.
    public static long WaitingSlot(long id) => id;

    public Relay Of(long id, long slot, long turn, bool upper = false) => new() { Id = id, Slot = slot, Label = LabelOf(slot, _labelLength, upper), Turn = turn };

    public IndexKey KeyOf(string index, long slot, bool other = false) => index == BySlot
        ? other ? IndexKey.Equal((int)slot) : IndexKey.Equal(slot)
        : IndexKey.Equal(LabelOf(slot, _labelLength, other));

    // Slots that begin a leaf of the index, as many as asked for, and one in the middle of a leaf.
    public (long[] AtBorders, long Within) Slots(string index, int count)
    {
        var leaves = index == BySlot
            ? IndexTree<long>.Of(Master, "Relay", BySlot).Leaves
            : IndexTree<string>.Of(Master, "Relay", ByLabel).Leaves.ConvertAll(leaf => leaf.ConvertAll(label => SlotOf(label)));
        var standing = leaves.Where(leaf => leaf[0] > FirstSlot + 10 && leaf.Count > 4).ToList();
        Assert.True(standing.Count > count + 1, $"{index} has {standing.Count} full leaves.");

        return ([.. Enumerable.Range(1, count).Select(place => standing[place * standing.Count / (count + 1)][0])], standing[0][standing[0].Count / 2]);
    }

    // A read of the slot goes from one leaf to the next before it takes a root: its owner is a late one or it has none.
    public void ExpectBorder(string index, long slot)
    {
        foreach (var node in Nodes)
        {
            // Under the lock of the writes, so that the last publication is over, the removal of its old entries included.
            Assert.Equal(0, node.Counters.QueuedWrites);
            var met = new List<RootHandle>();
            node.ArmReadSwitch(Meet);
            node.Set<Relay>().Index(index).TryGet(KeyOf(index, slot), out var owner);
            node.ArmReadSwitch(static _ => { });
            node.Set<Relay>().Get(1L);

            Assert.True(met[0] == default && met.Count == 2, $"{index} has no border at {slot} on the {NameOf(node)}: the read met {string.Join(", ", met)} and found {owner?.Id}.");

            void Meet(RootHandle root)
            {
                met.Add(root);
                node.ArmReadSwitch(Meet);
            }
        }
    }

    public string NameOf(EngineDatabase node) => ReferenceEquals(node, Master) ? "master" : "child";

    // The child is at the position of its master.
    public async Task FollowAsync()
    {
        if (Child is not null)
        {
            await Child.WaitForPositionAsync(Master.Position, Bound);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Child is not null)
        {
            await Child.DisposeAsync();
        }

        await Master.DisposeAsync();
    }

    private async Task InsertAsync(IEnumerable<(long Id, long Slot)> relays)
    {
        var given = relays.ToList();
        var sequence = (long)Master.Position.Sequence + 1;
        using var batch = Master.CreateWriteBatch();

        for (var place = 0; place < given.Count; place++)
        {
            batch.Insert(Of(given[place].Id, given[place].Slot, SlotOwner.TurnOf(sequence, place, given.Count)));
        }

        await batch.CommitAsync();
    }
}
