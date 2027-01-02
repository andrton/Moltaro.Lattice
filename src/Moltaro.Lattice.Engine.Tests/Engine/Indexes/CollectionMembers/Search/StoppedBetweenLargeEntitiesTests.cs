using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Sets;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// A step that looks at the members of many large entities and returns none sees that it is stopped after a few of them
// (docs/design/ordered-index.md, "How a range is walked", 7): a look at the members of one can take milliseconds, and until
// the round ends nobody is answered, a close and the memory that writes retired included. It is stopped at a root it takes
// (EngineDatabase.ArmReadSwitch).
public sealed class StoppedBetweenLargeEntitiesTests(LargeShelves large) : IClassFixture<LargeShelves>
{
    // The step is stopped at this root, and may take a few more. One that has to make room takes its first root twice.
    private const int StoppedAt = 3;

    private const int Few = 2;

    public static TheoryData<string, string> Cases => new MatrixTheoryData<string, string>(
        ["a condition of a search over members", "a condition of a search over a field", "the key of each match that an Offset skips"],
        ["cancelled", "out of time"]);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Search_that_looks_at_very_many_members_of_each_entity_ends_a_few_entities_after_it_is_stopped(string looksAt, string end)
    {
        var shelves = large.Database.Set<Shelf<long, long?>>();
        var ofNone = shelves.Index("ByMember").Condition(IndexKey.Equal(-1L));
        var (searched, key, offset, condition) = looksAt switch
        {
            "a condition of a search over members" => ("ByElement", IndexKey.All, 0, ofNone),
            "a condition of a search over a field" => ("ByRow", IndexKey.Equal(1), 0, ofNone),
            _ => ("ByMember", IndexKey.Equal((long)LargeShelves.Members), LargeShelves.Shelves, null),
        };
        using var cancellation = new CancellationTokenSource();
        var taken = 0;
        large.Database.ArmReadSwitch(Take);

        var failure = await Record.ExceptionAsync(() =>
            OwnThread.Run(() => HasMatch((SetOperations)ofNone.Owner, shelves.Index(searched), key, offset, condition, cancellation.Token)).WaitAsync(TestWait.Bound));

        Assert.True(failure is not null, $"The search was {end} at root {StoppedAt} it took and ended as if it were not, after {taken}.");
        Assert.InRange(taken, StoppedAt, StoppedAt + Few);

        if (end == "cancelled")
        {
            Assert.IsType<OperationCanceledException>(failure, exactMatch: false);
        }
        else
        {
            Assert.Equal(LatticeLimitEnum.ReadTime, Assert.IsType<LatticeException>(failure).Limit);
        }

        // On the thread of the search, inside the protection of reads.
        void Take(RootHandle root)
        {
            if (++taken == StoppedAt)
            {
                if (end == "cancelled")
                {
                    cancellation.Cancel();
                }
                else
                {
                    large.PassTheTimeLimit();
                }
            }

            large.Database.ArmReadSwitch(Take);
        }
    }

    // One step of a search, the one by which Find with options says whether it has more, with the token that Find does not take.
    private static bool HasMatch(SetOperations operations, ILatticeIndex<Shelf<long, long?>> searched, IndexKey key, int offset,
        LatticeIndexCondition<Shelf<long, long?>>? condition, CancellationToken cancellationToken)
    {
        var place = operations.Table.PlaceOf(searched.Definition);
        var bound = operations.BindKeys(place, key).Key;
        var search = operations.StartSearch(place, bound, reverse: false, offset, out var index);
        var conditions = SearchCondition.Of<Shelf<long, long?>>(operations, condition is null ? [] : [condition]);

        foreach (ref var asked in conditions.AsSpan())
        {
            asked.TakeIndex(operations.Table.Indexes);
        }

        return operations.HasMore(ref search, index, bound, conditions, cancellationToken);
    }
}
