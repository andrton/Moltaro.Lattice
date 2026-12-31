using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.SearchAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.SeveralIndexes;

// An entity that a condition of a search rejects: it is judged in the state the step has taken, costs no allocation, however
// many of them there are, and is not remembered, so that a write that makes it match ahead of the search lets it be found
// (docs/design/ordered-index.md, "Conditions on several indexes"). Of Ranked: ByNumber is searched, and the conditions are of
// ByRegion.
[Collection<ManagedAllocationCollection>]
public sealed class RejectedEntitiesTests
{
    private const int Kept = 5;

    public static TheoryData<string, string> Cases => new MatrixTheoryData<string, string>(
        ["an exact condition", "a range", "a set"], ["one number", "a range of numbers"]);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Search_allocates_for_the_entities_it_returns_and_nothing_for_those_a_condition_rejects(string kind, string by)
    {
        var region = kind switch
        {
            "an exact condition" => IndexKey.Equal("EU"),
            "a range" => IndexKey.All.Range(IndexBound.Inclusive("EA"), IndexBound.Exclusive("EV")),
            _ => IndexKey.In<string>(["none", "EU", "ZZ"]),
        };
        var key = by == "one number" ? IndexKey.Equal(7L) : IndexKey.All.Range(IndexBound.Inclusive(0L), null);
        await using var few = await OpenAsync(kept: Kept, rejected: 60);
        await using var many = await OpenAsync(kept: Kept, rejected: 600);
        await using var more = await OpenAsync(kept: Kept + 3, rejected: 60);

        Expect<IndexSchema.Ranked>(node => node.Set<IndexSchema.Ranked>().Index, "through a class");
        Expect<LatticeRecord>(node => node.Set("Ranked").Index, "by name");

        void Expect<TEntity>(Func<ILatticeDatabase, Func<string, ILatticeIndex<TEntity>>> indexes, string access)
            where TEntity : class
        {
            // What one entity costs a search without conditions.
            var entity = (Lazy(more, Kept + 3, []) - Lazy(few, Kept, [])) / 3;

            Assert.True(entity > 0);
            Compare("Find", Lazy);
            Compare("Find with options", (node, found, conditions) => Measure(() => indexes(node)("ByNumber").Find(key, new LatticeFindOptions(), conditions).Items.Count, found));

            void Compare(string form, Func<ILatticeDatabase, int, LatticeIndexCondition<TEntity>[], long> measure)
            {
                var beside60 = measure(few, Kept, Conditions(few));
                var beside600 = measure(many, Kept, Conditions(many));
                var three = measure(more, Kept + 3, Conditions(more));

                Assert.True(beside60 == beside600, $"{form} {access} allocated {beside60} bytes beside 60 rejected entities and {beside600} beside 600.");
                Assert.True(three - beside60 == 3 * entity, $"{form} {access} allocated {three - beside60} bytes for three entities more, not {entity} for each.");
            }

            // Without conditions it finds the entities of the region by its own index.
            long Lazy(ILatticeDatabase node, int found, LatticeIndexCondition<TEntity>[] conditions)
            {
                var index = indexes(node)(conditions.Length == 0 ? "ByRegion" : "ByNumber");

                return Measure(() => Count(conditions.Length == 0 ? index.Find(IndexKey.Equal("EU")) : index.Find(key, conditions)), found);
            }

            LatticeIndexCondition<TEntity>[] Conditions(ILatticeDatabase node) => [indexes(node)("ByRegion").Condition(region), indexes(node)("ByRegion").Condition(IndexKey.All)];
        }
    }

    // The write comes at the root the step is about to take, after it met the entry of the entity.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Entity_whose_region_changes_as_a_step_comes_to_it_is_judged_by_the_state_it_would_be_returned_in(bool lazy)
    {
        await using var database = await OpenAsync(kept: 0, rejected: 1);
        var ranked = database.Set<IndexSchema.Ranked>();
        var inEurope = ranked.Index("ByRegion").Condition(IndexKey.Equal("EU"));

        Assert.Equal(["EU"], FoundWhileItMovesTo("EU"));
        Assert.Empty(FoundWhileItMovesTo("US"));

        string[] FoundWhileItMovesTo(string region)
        {
            database.ArmReadSwitch(_ => OwnThread.Run(() => ranked.ReplaceAsync(Of(1, region))).Wait(TestWait.Bound));

            var byNumber = ranked.Index("ByNumber");
            var found = lazy ? [.. byNumber.Find(IndexKey.Equal(7L), inEurope)] : byNumber.Find(IndexKey.Equal(7L), new LatticeFindOptions(), inEurope).Items;

            Assert.Equal(region, ranked.Get(1L)!.Region);

            return [.. found.Select(entity => entity.Region)];
        }
    }

    [Fact]
    public async Task Entity_a_search_rejected_and_that_a_write_makes_match_ahead_of_it_is_returned()
    {
        await using var database = await OpenAsync(kept: 0, rejected: 0);
        var ranked = database.Set<IndexSchema.Ranked>();

        foreach (var (id, region) in new[] { (1L, "US"), (2L, "EU"), (3L, "US"), (4L, "EU") })
        {
            await ranked.InsertAsync(Of(id, region, number: id));
        }

        using var steps = ranked.Index("ByNumber").Find(IndexKey.All, ranked.Index("ByRegion").Condition(IndexKey.Equal("EU"))).GetEnumerator();

        Assert.True(steps.MoveNext());
        Assert.Equal(2, steps.Current.Id);

        // The first, which the search has passed, comes to lie before the last, and the third, which it has not come to, matches.
        await ranked.ReplaceAsync(Of(1, "EU", number: 3));
        await ranked.ReplaceAsync(Of(3, "EU", number: 3));

        var rest = new List<long>();

        while (steps.MoveNext())
        {
            rest.Add(steps.Current.Id);
        }

        Assert.Equal([1, 3, 4], rest.Order());
    }

    // The entities of one number, the kept ones after the rejected, each stored in the same number of bytes.
    private static async Task<EngineDatabase> OpenAsync(int kept, int rejected)
    {
        var database = await EngineMaster.OpenAsync(IndexSchema.Utf8);

        for (var id = 1; id <= rejected + kept; id++)
        {
            await database.Set<IndexSchema.Ranked>().InsertAsync(Of(id, id <= rejected ? "US" : "EU"));
        }

        return database;
    }

    private static IndexSchema.Ranked Of(long id, string region, long number = 7) => new() { Id = id, Number = number, Login = $"login {id:D4}", Region = region };
}
