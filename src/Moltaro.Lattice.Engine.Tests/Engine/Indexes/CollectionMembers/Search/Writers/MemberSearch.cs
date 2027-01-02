using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers;

// A search that MembersUnderWritersTests makes beside the writer, as the test judges its answer: the members of a state that
// the key matches, and the condition, by a rule of the test's own.
internal sealed record MemberSearch(string Name, string Index, IndexKey Key, Func<long, bool> Takes)
{
    public (string Index, IndexKey Key, Func<Shelf<long, long?>, bool> Holds)? Condition { get; init; }

    public static IReadOnlyList<MemberSearch> All { get; } =
    [
        new("every member", "ByElement", IndexKey.All, _ => true),
        new("a range to the kept members", "ByElement", IndexKey.All.Range(IndexBound.Inclusive(25), null), member => member >= 25),
        new("a set of the kept members", "ByElement", IndexKey.In<long>([.. Enumerable.Range(1, MovingShelves.Count).Select(id => MovingShelves.KeptBy(id))]), member => member > 10_000),
        new("a range of members that move", "ByElement", IndexKey.All.Range(IndexBound.Inclusive(20), IndexBound.Exclusive(40)), member => member is >= 20 and < 40),
        new("a set of members that move", "ByElement", IndexKey.In<long>([3, 30, 12, 49]), member => member is 3 or 30 or 12 or 49),
        new("one member that moves", "ByMember", IndexKey.Equal(3), member => member == 3),
        new("every member, with a condition by one that moves", "ByElement", IndexKey.All, _ => true)
        {
            Condition = ("ByMember", IndexKey.Equal(1), shelf => shelf.Members.Contains(1)),
        },
        new("a set of members that move, with a condition by a range", "ByMember", IndexKey.In<long>([0, 3]), member => member is 0 or 3)
        {
            Condition = ("ByElement", IndexKey.All.Range(IndexBound.Inclusive(30), IndexBound.Inclusive(45)), shelf => shelf.Elements!.Any(member => member is >= 30 and <= 45)),
        },
        new("the token that a batch moves", "ByLineAndNote", IndexKey.Equal(MovingShelves.Token), member => member == MovingShelves.Token),
    ];

    // The members of the state that the key matches, in their order.
    public IReadOnlyList<long> MatchesOf(Shelf<long, long?> shelf) => [.. MembersOf(shelf).Select(member => member!.Value).Where(Takes).Order()];

    public bool IsAnswer(Shelf<long, long?> shelf) => MatchesOf(shelf).Count > 0 && (Condition is not { } condition || condition.Holds(shelf));

    // Whether every version of the shelf has one and the same matching member, so that the search has to return it.
    public bool IsPromised(long id) =>
        MovingShelves.Moves(id)
            ? id <= MovingShelves.Count && Index == "ByElement" && Condition is null && Takes(MovingShelves.KeptBy(id))
            : IsAnswer(MovingShelves.StateOf(id, 0));

    public override string ToString() => Name;

    private IEnumerable<long?> MembersOf(Shelf<long, long?> shelf) => Index switch
    {
        "ByElement" => shelf.Elements ?? [],
        "ByMember" => shelf.Members,
        _ => shelf.Lines.Select(line => line!.Value),
    };
}
