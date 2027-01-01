using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.SearchAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// A search over members with one to three conditions over members copies what it returns and nothing else: ten times as many
// candidates that the conditions reject allocate not a byte more, through a class and by name.
[Collection<ManagedAllocationCollection>]
public sealed class RejectedMembersAllocationTests
{
    private const int Kept = 5;

    // The member every shelf has, and the two that only the kept ones have.
    private const long Common = 7;
    private const long First = 1_000;
    private const long Second = 2_000;

    public static TheoryData<string, string, int> Cases => new MatrixTheoryData<string, string, int>(
        ["one value", "a set", "a range"], ["an exact condition", "a set", "a range"], [1, 2, 3]);

    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(Cases))]
    public async Task Search_allocates_for_the_entities_it_returns_and_nothing_for_those_a_condition_rejects(string by, string kind, int conditions)
    {
        var key = by switch
        {
            "one value" => IndexKey.Equal(Common),
            "a set" => IndexKey.In<long>([Common, 8]),
            _ => IndexKey.All.Range(IndexBound.Inclusive(Common), IndexBound.Exclusive(Common + 1)),
        };
        await using var few = await OpenAsync(rejected: 60);
        await using var many = await OpenAsync(rejected: 600);

        Expect<Shelf<long, long?>>(node => node.Set<Shelf<long, long?>>().Index, "through a class");
        Expect<LatticeRecord>(node => node.Set("Shelf").Index, "by name");

        void Expect<TEntity>(Func<ILatticeDatabase, Func<string, ILatticeIndex<TEntity>>> indexes, string access)
            where TEntity : class
        {
            Compare("Find", node => Count(indexes(node)("ByElement").Find(key, ConditionsOn(node))));
            Compare("Find with options", node => indexes(node)("ByElement").Find(key, new LatticeFindOptions(), ConditionsOn(node)).Items.Count);
            Compare("Find of a page in reverse", node => indexes(node)("ByElement").Find(key, new LatticeFindOptions { Reverse = true, Limit = Kept }, ConditionsOn(node)).Items.Count);

            void Compare(string form, Func<ILatticeDatabase, int> search)
            {
                var beside60 = Measure(() => search(few), Kept);
                var beside600 = Measure(() => search(many), Kept);

                Assert.True(beside60 == beside600, $"{form} {access} allocated {beside60} bytes beside 60 rejected entities and {beside600} beside 600.");
            }

            LatticeIndexCondition<TEntity>[] ConditionsOn(ILatticeDatabase node)
            {
                var (ofElement, ofLine) = (indexes(node)("ByElement"), indexes(node)("ByLineAndNote"));
                LatticeIndexCondition<TEntity>[] all = [ofElement.Condition(Of(First)), ofLine.Condition(Of(Second)), ofElement.Condition(IndexKey.All)];

                return all[..conditions];
            }
        }

        IndexKey Of(long member) => kind switch
        {
            "an exact condition" => IndexKey.Equal(member),
            "a set" => IndexKey.In<long>([member + 1, member]),
            _ => IndexKey.All.Range(IndexBound.Inclusive(member), IndexBound.Exclusive(member + 2)),
        };
    }

    // The kept shelves lie after the rejected ones of the same key. Each is stored in the same number of bytes.
    private static async Task<EngineDatabase> OpenAsync(int rejected)
    {
        var database = await EngineMaster.OpenAsync(ShelfAccess.Of("Int64").Compile("Utf8"));

        for (var id = 1; id <= rejected + Kept; id++)
        {
            var isKept = id > rejected;

            await database.Set<Shelf<long, long?>>().InsertAsync(new Shelf<long, long?>
            {
                Id = id,
                Elements = [.. Enumerable.Range(100, 12).Select(member => (long?)member), Common, isKept ? First : 500],
                Lines = [new ShelfLine<long?> { Value = 3 }, new ShelfLine<long?> { Value = isKept ? Second : 501 }],
            });
        }

        return database;
    }
}
