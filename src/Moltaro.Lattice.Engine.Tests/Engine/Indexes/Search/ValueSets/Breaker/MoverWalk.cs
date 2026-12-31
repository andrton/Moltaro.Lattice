namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// What one search by a set of movers returned, held step by step against the states the model has while the step walks: no
// other thread writes. A step owes every match of the values it has not come to yet, and of the value it is at only what kept
// its place, since it can see the end of a value with the last entity it returns of it. The contract owes only what keeps its
// indexed values; the rest holds by docs/design/ordered-index.md ("Entries and their order", "A set of values").
internal sealed class MoverWalk(MoverSearch search, bool reverse, bool skips, string what)
{
    private readonly List<MoverState> _returned = [];

    // The entity the search came to last, returned or not built.
    private MoverState? _reached;

    public IReadOnlyList<MoverState> Returned => _returned;

    // A step returned the state, and walked while the model had the states given.
    public void Take(MoverState state, IReadOnlyDictionary<long, MoverState> walked)
    {
        Assert.True(_returned.All(other => other.Id != state.Id), $"{what}: {state} came twice, after {Show(_returned)}.");
        Assert.True(walked.TryGetValue(state.Id, out var present) && present == state, $"{what}: {state} came, and it was {present?.ToString() ?? "deleted"}.");
        Assert.True(search.Matches(state), $"{what}: {state} does not match.");

        if (_returned.Count > 0)
        {
            Assert.True(Order(_returned[^1], state) <= 0, $"{what}: {state} came after {_returned[^1]}.");
        }

        ExpectNonePassed(walked.Values.Where(other => search.IsLater(state, other, reverse)), $"before {state}");
        _returned.Add(state);
        _reached = state;
    }

    // The build of the entity failed, after a step that walked while the model had the states given.
    public void Fail(long id, IReadOnlyDictionary<long, MoverState> walked)
    {
        var state = walked[id];

        ExpectNonePassed(walked.Values.Where(other => search.IsLater(state, other, reverse)), $"before {state}, whose build failed,");
        _reached = state;
    }

    public void End(IEnumerable<MoverState> walked) => ExpectNonePassed(walked, "before the end");

    // The look for more after a full page, while the model had the states given; whether the answer is right.
    public void ExpectMore(bool hasMore, IReadOnlyCollection<MoverState> walked)
    {
        if (!hasMore)
        {
            ExpectNonePassed(walked, "before the end of a page with no more");

            return;
        }

        Assert.True(skips || walked.Any(state => IsLeft(state) && Order(_returned[^1], state) <= 0), $"{what}: HasMore, and nothing follows {_returned[^1]}.");
    }

    private void ExpectNonePassed(IEnumerable<MoverState> walked, string where)
    {
        // Those skipped by Offset are not known.
        if (skips)
        {
            return;
        }

        var passed = walked.Where(state => IsLeft(state) && (_reached is null || search.IsLater(state, _reached, reverse))).ToList();

        Assert.True(passed.Count == 0, $"{what}: {Show(passed)} did not come {where}, after {Show(_returned)}; the search had come to {_reached?.ToString() ?? "nothing"}.");
    }

    private bool IsLeft(MoverState state) => search.Matches(state) && _returned.All(other => other.Id != state.Id);

    private int Order(MoverState left, MoverState right) => reverse ? search.Compare(right, left) : search.Compare(left, right);

    private static string Show(IReadOnlyCollection<MoverState> states) => states.Count == 0 ? "none" : string.Join(", ", states);
}
