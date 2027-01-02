using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;

// What a count holds against the memory limit of a read (LatticeDatabaseOptions.ReadMemoryLimit): the keys it remembers so that
// no entity counts twice, as the search by the same key does, and nothing of the entities.
public sealed class CountMemoryTests
{
    // One key more than the first table takes, and more than one round of a step.
    public static TheoryData<string, int> Cases => new MatrixTheoryData<string, int>(ItemSchema.Keys, [2, 13, 300]);

    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [MemberData(nameof(Cases))]
    public async Task Count_needs_the_keys_it_remembers_and_no_more_than_the_search_that_returns_the_entities_one_by_one(string by, int items)
    {
        var (index, key) = ItemSchema.SearchBy(by);
        var counting = await SmallestLimitAsync(items, database => database.Set<Item>().Index(index).Count(key));
        var searching = await SmallestLimitAsync(items, database => SearchAllocation.Count(database.Set<Item>().Index(index).Find(key)));

        Assert.True(counting <= searching, $"The count needs {counting} bytes, and the search {searching}.");

        if (by != "the full key")
        {
            Assert.True(counting >= items * sizeof(long), $"The count of {items} entities that it can meet again needs only {counting} bytes.");
        }
    }

    // One of them counts the values of a set, and the other nothing; what they reject is not remembered.
    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Count_with_conditions_needs_the_values_of_their_sets_and_nothing_for_what_they_reject()
    {
        const int Kept = 3;
        const int Items = 600;
        var ofCodes = IndexKey.Equal(ItemSchema.Counted);
        var withRange = await SmallestLimitAsync(Items, database => Count(database, ofCodes.Range(null, IndexBound.Inclusive(Item.Of(Kept, 0).Code))), Kept);
        var withSet = await SmallestLimitAsync(Items, database => Count(database, ofCodes.ThenIn<string>([.. Enumerable.Range(1, Kept).Select(id => Item.Of(id, 0).Code)])), Kept);

        Assert.True(withRange < (Items - Kept) * sizeof(long), $"The count needs {withRange} bytes, as if it remembered what the condition rejects.");

        // The values of a set lie in an array (SetMemoryTests).
        Assert.Equal(24 + (Kept * 32), withSet - withRange);

        static int Count(EngineDatabase database, IndexKey condition) =>
            database.Set<Item>().Index("ByNumberAndTag").Count(IndexKey.Equal(ItemSchema.Counted), database.Set<Item>().Index("ByNumberAndCode").Condition(condition));
    }

    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Count_by_the_full_key_of_a_unique_index_remembers_nothing()
    {
        await using var database = await ItemSchema.OpenAsync(ItemSchema.Items(20, note: 2_000), memoryLimit: 1);
        var byCode = database.Set<Item>().Index("ByCode");

        for (var id = 1; id <= 21; id++)
        {
            Assert.Equal(id <= 20 ? 1 : 0, byCode.Count(IndexKey.Equal(Item.Of(id, 0).Code)));
        }

        ExpectReadMemory(Record.Exception(() => byCode.Count(IndexKey.All)));
    }

    // The smallest limit under which the read finds the items. One byte less refuses it, as ReadMemory.
    private static async Task<long> SmallestLimitAsync(int items, Func<EngineDatabase, int> read, int? found = null)
    {
        var low = 1L;
        var high = 1L << 16;

        while (low < high)
        {
            var middle = (low + high) / 2;
            await using var database = await ItemSchema.OpenAsync(ItemSchema.Items(items), middle);
            var result = 0;
            var refusal = Record.Exception(() => result = read(database));

            if (refusal is null)
            {
                Assert.Equal(found ?? items, result);
                high = middle;
            }
            else
            {
                ExpectReadMemory(refusal);
                low = middle + 1;
            }
        }

        return low;
    }

    private static void ExpectReadMemory(Exception? failure)
    {
        var refusal = Assert.IsType<LatticeException>(failure);

        Assert.Equal((LatticeErrorEnum.ReadLimitExceeded, LatticeLimitEnum.ReadMemory), (refusal.Error, refusal.Limit));
    }
}
