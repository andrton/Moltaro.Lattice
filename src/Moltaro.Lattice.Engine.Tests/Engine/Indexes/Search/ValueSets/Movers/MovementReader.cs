using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Movers;

// One reader of SetsUnderWritersTests: searches one node by sets or with conditions, a form after the other, and holds each
// step only against what the node had promised before that step began.
internal sealed class MovementReader(Movement movement, EngineDatabase node, bool isChild, int reader,
    IReadOnlyList<(MoverSearch Search, IndexKey Key, LatticeIndexCondition<Mover>[] Conditions)> searched)
{
    private static readonly MoverPartEnum[] Three = [MoverPartEnum.Group, MoverPartEnum.Tag, MoverPartEnum.Number];

    // The groups 1 and 3 lie between those of the set or beside them, and so do their entities.
    public static readonly IReadOnlyList<MoverSearch> BySets =
    [
        new("ByGroup", [MoverPartEnum.Group], [[5, 2, null, 4, 2]], 0, null),
        new("ByGroupTagNumber", Three, [[4, null, 2], ["b"]], 0, null),
        new("ByGroupTagNumber", Three, [[2], ["A", null, "b"]], 1, (1, 3)),
        new("ByWide", Three, [[5, 4, 2, 1]], 0, null),
        new("ByWide", Three, [[1, 2, 5], ["a"], [3L]], 0, null),
        new("BySlot", [MoverPartEnum.Slot], [[.. Enumerable.Range(1, Movement.Slots).Reverse().Select(slot => (object?)slot)]], 0, null),
    ];

    // A write moves a mover through the groups and its tag and number with it, and an exchange its slot, so it goes in and out of
    // a condition, in and out of the walked key, or both at once. Of the group 2 and of the group 5 are those of the tag b.
    public static readonly IReadOnlyList<MoverSearch> WithConditions =
    [
        new("ByGroup", [MoverPartEnum.Group], [], null, null)
        {
            Conditions = [new("BySlot", [MoverPartEnum.Slot], [[null]], null, null), new("ByTagSlot", [MoverPartEnum.Tag, MoverPartEnum.Slot], [["A", null]], 0, null)],
        },
        new("ByGroup", [MoverPartEnum.Group], [[5, 2, null, 1]], 0, null) { Conditions = [new("ByGroupTagNumber", Three, [[1, 2, 5], ["b"]], 0, (1, 3))] },
        new("BySlot", [MoverPartEnum.Slot], [[.. Enumerable.Range(1, Movement.Slots).Select(slot => (object?)slot)]], 0, null)
        {
            Conditions = [new("ByWide", Three, [[4, 1, 2, 3]], 0, null)],
        },
        new("ByTagSlot", [MoverPartEnum.Tag, MoverPartEnum.Slot], [["B"]], null, null) { Conditions = [new("ByGroup", [MoverPartEnum.Group], [[2, 5]], 0, null)] },
        new("ByWide", Three, [], null, null)
        {
            Conditions = [new("ByGroup", [MoverPartEnum.Group], [[1, 2, 3]], 0, null), new("ByGroup", [MoverPartEnum.Group], [[3, null, 5, 1]], 0, null)],
        },
        new("ByGroupTagNumber", Three, [[3], [null]], null, (0, 2)) { Conditions = [new("BySlot", [MoverPartEnum.Slot], [], null, null)] },
    ];

    private static readonly string[] Forms = ["lazy", "with options", "in reverse"];

    private int _read;

    public int Searches { get; private set; }

    public int Moved { get; private set; }

    public void Read()
    {
        var number = reader + _read++;
        var (search, key, conditions) = searched[number % searched.Count];
        var form = number / searched.Count % Forms.Length;
        var returned = new List<MoverState>();
        var what = $"Reader {reader} on the {(isChild ? "child" : "master")} at {node.Position}, {search}, {Forms[form]}";
        var byClass = node.Set<Mover>().Index(search.Index);

        Searches++;

        if (form == 0)
        {
            using var steps = (conditions.Length == 0 ? byClass.Find(key) : byClass.Find(key, conditions)).GetEnumerator();

            while (true)
            {
                var promised = Promised();

                if (!steps.MoveNext())
                {
                    break;
                }

                Take(what, search, promised, returned, MoverState.Of(steps.Current), reverse: false);
            }
        }
        else
        {
            var promised = Promised();
            var options = new LatticeFindOptions { Reverse = form == 2 };
            var found = conditions.Length == 0 ? byClass.Find(key, options) : byClass.Find(key, options, conditions);

            foreach (var mover in found.Items)
            {
                Take(what, search, promised, returned, MoverState.Of(mover), reverse: form == 2);
            }
        }

        var missed = Movement.Resting().Where(state => search.Matches(state) && !returned.Contains(state)).ToList();

        Assert.True(missed.Count == 0, $"{what}: {string.Join(", ", missed)} never move and did not come, {returned.Count} came.");
    }

    // The versions the node shows at the least from here on: on the master those of every write that completed, on the child
    // those of a position it has reached.
    private long[] Promised()
    {
        if (!isChild)
        {
            return movement.Done();
        }

        var mark = movement.Latest;
        OwnThread.Wait(node.WaitForPositionAsync(mark.Position, TestWait.Bound));

        return mark.Versions;
    }

    private void Take(string what, MoverSearch search, long[] promised, List<MoverState> returned, MoverState state, bool reverse)
    {
        Assert.True(returned.All(other => other.Id != state.Id), $"{what}: {state} came twice, first as {returned.Find(other => other.Id == state.Id)}.");
        Assert.True(search.Matches(state), $"{what}: {state} does not match.");
        Assert.True(state.Version >= promised[state.Id], $"{what}: {state} is older than the version {promised[state.Id]} promised before the step.");
        Assert.True(state.Version <= movement.Begun(state.Id) && movement.IsWritten(state), $"{what}: {state} is no state a write left.");

        if (returned.Count > 0)
        {
            var order = search.Compare(returned[^1], state);
            Assert.True(reverse ? order >= 0 : order <= 0, $"{what}: {state} came after {returned[^1]}.");
        }

        returned.Add(state);
        Moved += Movement.Moves(state.Id) ? 1 : 0;
    }
}
