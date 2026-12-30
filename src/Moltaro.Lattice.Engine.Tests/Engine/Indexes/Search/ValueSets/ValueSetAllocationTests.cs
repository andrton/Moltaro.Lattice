using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.SearchAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets;

// What a key of many values and a search by it allocate, measured as SearchObjectAllocationTests measures. A value of a
// key is 32 bytes and the head of an array 24.
[Collection<ManagedAllocationCollection>]
public sealed class ValueSetAllocationTests
{
    private const long Value = 32;

    private const long ArrayHead = 24;

    // The rows that match, whatever the number of values: those of the numbers 1 to 5.
    private const int Matching = 5;

    private static IndexKey _made;

    [Fact]
    public void Key_allocates_nothing_up_to_four_values_and_then_one_array_a_value_and_a_set_one_copy()
    {
        long[] set = [.. Enumerable.Range(1, 10).Select(value => (long)value)];
        var four = IndexKey.Equal(1L, 2L, 3L, 4L);
        var five = four.ThenEqual(5L);

        var one = Made(() => IndexKey.Equal(1L));
        var added = Made(() => IndexKey.Equal(1L).ThenEqual("two").ThenEqual(3).ThenEqual<long?>(null));
        var fifth = Made(() => four.ThenEqual(5L));
        var sixth = Made(() => five.ThenEqual(6L));
        var first = Made(() => IndexKey.In<long>(set));
        var second = Made(() => IndexKey.Equal(1L).ThenIn<long>(set));
        var afterFive = Made(() => five.ThenIn<long>(set));

        Assert.Equal(0, one);
        Assert.Equal(0, added);

        // The fourth value and those after it.
        Assert.Equal(ArrayHead + (2 * Value), fifth);
        Assert.Equal(ArrayHead + (3 * Value), sixth);

        Assert.Equal(ArrayHead + (10 * Value), first);
        Assert.Equal(ArrayHead + (10 * Value), second);
        Assert.Equal(ArrayHead + (10 * Value) + ArrayHead + (3 * Value), afterFive);
    }

    [Theory]
    [InlineData("the first field")]
    [InlineData("the fifth field")]
    public async Task Search_by_a_set_makes_nothing_for_a_value_beyond_its_place_in_one_copy(string place)
    {
        await using var database = await EngineMaster.OpenAsync(WideSchema.Schema);

        // Each number once as the first field, and once as the fifth of rows alike in the four before it.
        for (var number = 1; number <= Matching; number++)
        {
            await WideSchema.InsertAsync(database,
            [
                new Wide { Id = number, A = number, B = "a" },
                new Wide { Id = 100 + number, A = 0, B = "a", C = 1, D = "a", E = number },
            ]);
        }

        var few = KeyOf(place, 10);
        var many = KeyOf(place, 110);
        var byClass = database.Set<Wide>().Index("BySix");
        var byName = database.Set("Wide").Index("BySix");

        foreach (var reverse in new[] { false, true })
        {
            var options = new LatticeFindOptions { Reverse = reverse };

            Expect("Find with options through a class", few, many, key => byClass.Find(key, options).Items.Count);
            Expect("Find with options by name", few, many, key => byName.Find(key, options).Items.Count);
        }

        Expect("Find through a class", few, many, key => Count(byClass.Find(key)));
        Expect("Find by name", few, many, key => Count(byName.Find(key)));
    }

    // The search by a hundred values more, none of which matches, allocates their places and nothing else.
    private static void Expect(string form, IndexKey few, IndexKey many, Func<IndexKey, int> search)
    {
        var byFew = Measure(() => search(few), Matching);
        var byMany = Measure(() => search(many), Matching);

        Assert.True(byMany - byFew == 100 * Value, $"{form}: a search by 10 values allocated {byFew} bytes and one by 110 values {byMany}, not {100 * Value} more.");
    }

    // A set of the numbers from 1 to the count, in no order.
    private static IndexKey KeyOf(string place, int count)
    {
        int?[] numbers = [.. Enumerable.Range(1, count).Select(number => (int?)(number * 7 % (count + 1)))];

        return place == "the first field" ? IndexKey.In<int?>(numbers) : IndexKey.Equal<int?, string?, long?, string?>(0, "a", 1, "a").ThenIn<int?>(numbers);
    }

    private static long Made(Func<IndexKey> make) => Measure(() =>
    {
        _made = make();

        return 1;
    }, found: 1);
}
