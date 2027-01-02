using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.SearchAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;

// A count copies no entity (ILatticeIndex.Count): what it allocates does not grow with the entities, and with their number only
// by the keys it remembers, through a class and by name.
[Collection<ManagedAllocationCollection>]
public sealed class CountAllocationTests
{
    private const int Few = 300;

    private const int Many = 10 * Few;

    // More than the tables of the remembered keys take for one key of 8 bytes, the smaller tables before the last one included,
    // and less than the smallest copy of an item.
    private const int MostForAKey = 48;

    public static TheoryData<string> Keys => [.. ItemSchema.Keys];

    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [MemberData(nameof(Keys))]
    public async Task Count_allocates_nothing_for_an_entity_but_the_key_it_remembers(string by)
    {
        var (index, key) = ItemSchema.SearchBy(by);
        await using var few = await ItemSchema.OpenAsync(ItemSchema.Items(Few));
        await using var large = await ItemSchema.OpenAsync(ItemSchema.Items(Few, note: 4_000));
        await using var many = await ItemSchema.OpenAsync(ItemSchema.Items(Many));

        Expect("through a class", node => node.Set<Item>().Index(index).Count(key));
        Expect("by name", node => node.Set("Item").Index(index).Count(key));

        void Expect(string access, Func<ILatticeDatabase, int> count)
        {
            var ofFew = Measure(() => count(few), Few);
            var ofLarge = Measure(() => count(large), Few);
            var ofMany = Measure(() => count(many), Many);

            Assert.True(ofFew == ofLarge, $"{access}: {Few} small entities took {ofFew} bytes and {Few} large ones {ofLarge}.");
            Assert.True(ofMany - ofFew <= (Many - Few) * (long)MostForAKey, $"{access}: {Few} entities took {ofFew} bytes and {Many} took {ofMany}.");
        }
    }

    // The kept ones lie after the others in every index. Both counts go over more than one round of a step, and so keep the place
    // they stand at between two of them.
    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [MemberData(nameof(Keys))]
    public async Task Count_allocates_nothing_for_an_entity_that_a_condition_rejects(string by)
    {
        const int Kept = 5;
        var (index, key) = ItemSchema.SearchBy(by);
        var condition = IndexKey.Equal(ItemSchema.Counted).Range(IndexBound.Inclusive(Item.Of(100_000, 0).Code), null);
        await using var few = await OpenAsync(Few);
        await using var many = await OpenAsync(Many);

        Expect(node => node.Set<Item>().Index(index).Count(key, node.Set<Item>().Index("ByNumberAndCode").Condition(condition)));
        Expect(node => node.Set("Item").Index(index).Count(key, node.Set("Item").Index("ByNumberAndCode").Condition(condition)));

        void Expect(Func<ILatticeDatabase, int> count) => Assert.Equal(Measure(() => count(few), Kept), Measure(() => count(many), Kept));

        static Task<EngineDatabase> OpenAsync(int rejected) =>
            ItemSchema.OpenAsync([.. ItemSchema.Items(rejected), .. ItemSchema.Items(Kept, firstId: 100_000)]);
    }

    [Fact(Skip = BeginningsAndCounts.SkipReason)]
    public async Task Count_by_the_full_key_of_a_unique_index_allocates_the_same_whatever_the_entity()
    {
        await using var few = await ItemSchema.OpenAsync(ItemSchema.Items(Few));
        await using var large = await ItemSchema.OpenAsync(ItemSchema.Items(Many, note: 400));
        var key = IndexKey.Equal(Item.Of(Few / 2, 0).Code);

        Assert.Equal(Measure(() => few.Set<Item>().Index("ByCode").Count(key), 1), Measure(() => large.Set<Item>().Index("ByCode").Count(key), 1));
    }
}
