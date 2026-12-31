using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets;

// What the values of a set count against ReadMemoryLimit at its boundary, in the key of a search and in its conditions: the
// limit the search needs lets it through and one byte less refuses it, wherever in the set the refusal falls, and every step
// after that is refused the same way (LatticeDatabaseOptions.ReadMemoryLimit).
public sealed class SetMemoryTests
{
    // The array of the values and each of them, equal ones and those without a match as well.
    private const long SetBytes = 24 + (6 * 32);

    // The table of the keys a search returned that follows its first (AnswerMemoryTests.KeysBytes), for the thirteenth key.
    private const long MoreKeys = (32 * 8) + 8;

    // Twelve entities have a number of the set, five of them the first.
    private static readonly long[] Twelve = [1, 1, 1, 1, 1, 3, 5, 5, 5, 5, 5, 5];

    private static IndexKey Key => IndexKey.In<long>([5, 1, 3, 3, 8, 1]);

    [Fact]
    public async Task Lazy_search_by_a_set_needs_its_values_and_the_keys_it_returned()
    {
        Assert.Equal(12, await LazyAsync(Twelve, SetBytes + AnswerMemoryTests.KeysBytes, refused: false));
        Assert.Equal(0, await LazyAsync(Twelve, SetBytes + AnswerMemoryTests.KeysBytes - 1, refused: true));
        Assert.Equal(0, await LazyAsync(Twelve, SetBytes - 1, refused: true));

        // The thirteenth, of the last value, needs a larger table beside the first.
        long[] thirteen = [.. Twelve, 5];

        Assert.Equal(12, await LazyAsync(thirteen, SetBytes + AnswerMemoryTests.KeysBytes + MoreKeys - 1, refused: true));
        Assert.Equal(13, await LazyAsync(thirteen, SetBytes + AnswerMemoryTests.KeysBytes + MoreKeys, refused: false));
    }

    // Two sets of conditions and that of the key, or none in the key. A condition without a set counts nothing, and neither does
    // an entity that a condition rejects.
    [Fact]
    public async Task Search_with_conditions_needs_the_values_of_every_set_and_what_it_returned_and_nothing_for_what_they_reject()
    {
        const long sets = SetBytes + 24 + (2 * 32);

        Assert.Equal(6, await LazyAsync(Twelve, sets + AnswerMemoryTests.KeysBytes, refused: false, FindFives));
        Assert.Equal(0, await LazyAsync(Twelve, sets + AnswerMemoryTests.KeysBytes - 1, refused: true, FindFives));
        Assert.Equal(6, await LazyAsync(Twelve, SetBytes + sets + AnswerMemoryTests.KeysBytes, refused: false, FindFivesBySet));
        Assert.Equal(0, await LazyAsync(Twelve, SetBytes + sets + AnswerMemoryTests.KeysBytes - 1, refused: true, FindFivesBySet));

        // More than a round of a step, all rejected.
        long[] sevens = [.. Enumerable.Repeat(7L, 300)];

        Assert.Equal(0, await LazyAsync(sevens, sets, refused: false, byNumber => byNumber.Find(IndexKey.Equal(7L), Conditions(byNumber))));
        Assert.Equal(0, await LazyAsync(sevens, sets - 1, refused: true, byNumber => byNumber.Find(IndexKey.Equal(7L), Conditions(byNumber))));

        // The six fives of the twelve in a list of 8.
        const long answer = sets + AnswerMemoryTests.KeysBytes + (8 * 8) + (6 * (long)IndexSchema.CountedFixedSize);

        Assert.Equal(6, await PageAsync(answer, byNumber => byNumber.Find(IndexKey.Equal(5L), new LatticeFindOptions(), Conditions(byNumber))));
        Assert.Null(await PageAsync(answer - 1, byNumber => byNumber.Find(IndexKey.Equal(5L), new LatticeFindOptions(), Conditions(byNumber))));

        static IEnumerable<IndexSchema.Counted> FindFives(ILatticeIndex<IndexSchema.Counted> byNumber) => byNumber.Find(IndexKey.Equal(5L), Conditions(byNumber));

        static IEnumerable<IndexSchema.Counted> FindFivesBySet(ILatticeIndex<IndexSchema.Counted> byNumber) =>
            byNumber.Find(Key, [.. Conditions(byNumber), byNumber.Condition(IndexKey.Equal(5L))]);

        static LatticeIndexCondition<IndexSchema.Counted>[] Conditions(ILatticeIndex<IndexSchema.Counted> byNumber) =>
            [byNumber.Condition(Key), byNumber.Condition(IndexKey.All), byNumber.Condition(IndexKey.In<long>([9, 5]))];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Find_with_options_by_a_set_needs_its_values_and_everything_its_answer_holds(bool reverse)
    {
        // A list of 16 references for the twelve.
        const long answer = SetBytes + AnswerMemoryTests.KeysBytes + (16 * 8) + (12 * (long)IndexSchema.CountedFixedSize);

        Assert.Equal(12, await PageAsync(answer, byNumber => byNumber.Find(Key, new LatticeFindOptions { Reverse = reverse })));
        Assert.Null(await PageAsync(answer - 1, byNumber => byNumber.Find(Key, new LatticeFindOptions { Reverse = reverse })));

        // Seven of them with a list of 8, and the look for more over the border of a value needs nothing.
        const long seven = SetBytes + AnswerMemoryTests.KeysBytes + (8 * 8) + (7 * (long)IndexSchema.CountedFixedSize);

        Assert.Equal(7, await PageAsync(seven, byNumber => byNumber.Find(Key, new LatticeFindOptions { Reverse = reverse, Offset = 1, Limit = 7 })));
        Assert.Null(await PageAsync(seven - 1, byNumber => byNumber.Find(Key, new LatticeFindOptions { Reverse = reverse, Offset = 1, Limit = 7 })));
    }

    // A search that stands at entries counts them too.
    [Fact]
    public async Task Set_of_one_value_before_a_range_needs_what_the_value_itself_needs()
    {
        var range = (IndexBound.Inclusive("a"), IndexBound.Inclusive("c"));
        var byValue = await SmallestLimitAsync(IndexKey.Equal("m").Range(range.Item1, range.Item2));
        var bySet = await SmallestLimitAsync(IndexKey.In(["m"]).Range(range.Item1, range.Item2));

        Assert.Equal(byValue, bySet);
    }

    // In every form of Find and in a condition, which makes a search remember from its first step on: the six fives.
    [Fact]
    public async Task Set_of_equal_values_needs_what_the_value_itself_needs()
    {
        const long page = AnswerMemoryTests.KeysBytes + (8 * 8) + (6 * (long)IndexSchema.CountedFixedSize);
        var value = IndexKey.Equal(5L);

        foreach (var key in new[] { value, IndexKey.In<long>([5, 5, 5]) })
        {
            Assert.Equal(6, await PageAsync(page, byNumber => byNumber.Find(key, new LatticeFindOptions())));
            Assert.Null(await PageAsync(page - 1, byNumber => byNumber.Find(key, new LatticeFindOptions())));

            foreach (var other in new[] { value, IndexKey.In<long>([5, 5]) })
            {
                Assert.Equal(6, await LazyAsync(Twelve, AnswerMemoryTests.KeysBytes, refused: false, byNumber => byNumber.Find(key, byNumber.Condition(other))));
                Assert.Equal(0, await LazyAsync(Twelve, AnswerMemoryTests.KeysBytes - 1, refused: true, byNumber => byNumber.Find(key, byNumber.Condition(other))));
            }
        }
    }

    [Fact]
    public async Task Set_without_a_value_needs_no_memory()
    {
        Assert.Equal(0, await LazyAsync(Twelve, 1, refused: false, byNumber => byNumber.Find(IndexKey.In<long>([]))));
        Assert.Equal(0, await LazyAsync(Twelve, 1, refused: false, byNumber => byNumber.Find(IndexKey.Equal(5L), byNumber.Condition(IndexKey.In<long>([])))));
    }

    // The entities a lazy search returned, by the set or as given, and that it was refused then for good, or ended.
    private static async Task<int> LazyAsync(long[] numbers, long limit, bool refused,
        Func<ILatticeIndex<IndexSchema.Counted>, IEnumerable<IndexSchema.Counted>>? find = null)
    {
        await using var database = await OpenAsync(numbers, limit);
        var byNumber = database.Set<IndexSchema.Counted>().Index("ByNumber");
        using var steps = (find is null ? byNumber.Find(Key) : find(byNumber)).GetEnumerator();
        var returned = 0;

        try
        {
            while (steps.MoveNext())
            {
                returned++;
            }

            Assert.False(refused, $"The search ended under a limit of {limit} bytes.");
            Assert.False(steps.MoveNext());
        }
        catch (LatticeException refusal) when (refused)
        {
            ExpectReadMemory(refusal);

            for (var step = 0; step < 3; step++)
            {
                ExpectReadMemory(Assert.Throws<LatticeException>(() => steps.MoveNext()));
            }
        }

        return returned;
    }

    // The entities of a page, or null when it is refused.
    private static async Task<int?> PageAsync(long limit, Func<ILatticeIndex<IndexSchema.Counted>, LatticeFindResult<IndexSchema.Counted>> find)
    {
        await using var database = await OpenAsync(Twelve, limit);

        try
        {
            return find(database.Set<IndexSchema.Counted>().Index("ByNumber")).Items.Count;
        }
        catch (LatticeException refusal)
        {
            ExpectReadMemory(refusal);

            return null;
        }
    }

    // The smallest limit under which a lazy search of five entities returns them, by halves.
    private static async Task<long> SmallestLimitAsync(IndexKey key)
    {
        var (refused, enough) = (1L, 4_096L);

        while (enough - refused > 1)
        {
            var limit = (refused + enough) / 2;
            await using var database = await OpenAsync([], limit);
            var tripled = database.Set<IndexSchema.Tripled>();

            for (var id = 1; id <= 5; id++)
            {
                await tripled.InsertAsync(new IndexSchema.Tripled { Id = id, First = "m", Second = id % 2 == 0 ? "a" : "b", Third = new string('t', 10 * id) });
            }

            try
            {
                Assert.Equal(5, tripled.Index("ByAll").Find(key).Count());
                enough = limit;
            }
            catch (LatticeException refusal)
            {
                ExpectReadMemory(refusal);
                refused = limit;
            }
        }

        return enough;
    }

    private static async Task<ILatticeDatabase> OpenAsync(long[] numbers, long limit)
    {
        var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = IndexSchema.Utf8,
            ReadMemoryLimit = limit,
        });

        foreach (var (place, number) in numbers.Index())
        {
            await database.Set<IndexSchema.Counted>().InsertAsync(new IndexSchema.Counted { Id = place + 1, Number = number });
        }

        return database;
    }

    private static void ExpectReadMemory(LatticeException refusal) =>
        Assert.Equal((LatticeErrorEnum.ReadLimitExceeded, LatticeLimitEnum.ReadMemory), (refusal.Error, refusal.Limit));
}
