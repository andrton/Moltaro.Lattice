using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

// Searches with conditions where an answer is easily one entity too many or too few: at the ends of a condition, over
// long runs of entities that a condition rejects, at the one owner of a unique value, at a null, and at texts that differ
// only at their ends. The expected answers are those of the model of each index (NumberedSearch), or written out.
public sealed class SeveralIndexesAtTheirBordersTests
{
    // Of the runs that a condition rejects whole: more than twice what a step looks at in one round.
    private const int Rejected = 600;

    private static readonly long[] Numbers = [long.MinValue, -7, -1, 0, 1, 9, long.MaxValue];

    [Fact]
    public async Task Every_kind_of_key_and_of_condition_over_two_numbers_and_a_unique_code_finds_what_the_models_do()
    {
        // Every pair of numbers twice; a third of the rows have no code.
        Numbered[] rows =
        [
            .. Enumerable.Range(0, 2 * Numbers.Length * Numbers.Length).Select(id => new Numbered
            {
                Id = id,
                First = Numbers[id % Numbers.Length],
                Second = Numbers[id / Numbers.Length % Numbers.Length],
                Code = id % 3 == 0 ? null : CodeOf(id),
            }),
        ];
        await using var database = await NumberedSchema.OpenAsync(rows);
        NumberedSearch[] searches = [.. OfNumbers("ByFirst"), .. OfNumbers("BySecond"), .. OfCodes()];

        foreach (var called in searches)
        {
            foreach (var condition in searches)
            {
                called.Expect(database, rows, [condition], (0, null), (1, 3), (6, 8));
            }
        }
    }

    // Two entities of 1,802 match everything, with a run that a condition rejects before, between and after them.
    [Fact]
    public async Task Long_runs_of_rejected_entities_are_passed_and_counted_nowhere()
    {
        const int one = Rejected + 1;
        const int other = (2 * Rejected) + 2;
        Numbered[] rows =
        [
            .. Enumerable.Range(1, (3 * Rejected) + 2).Select(id => new Numbered
            {
                Id = id,
                First = id,
                Second = 7,
                Code = id is one or other ? CodeOf(id) : null,
            }),
        ];
        await using var database = await NumberedSchema.OpenAsync(rows);
        var twoCodes = NumberedSearch.In("ByCode", CodeOf(other), CodeOf(one));
        var anyCode = NumberedSearch.Range("ByCode", RangeEnd.Including("a"), null);
        (int, int?)[] pages = [(0, null), (0, 1), (0, 2), (0, 3), (1, 1), (1, 2), (2, 1), (2, null)];

        foreach (var called in new[]
        {
            NumberedSearch.All("ByFirst"), NumberedSearch.Range("ByFirst", RangeEnd.Including(1L), RangeEnd.Excluding(5_000L)),
            NumberedSearch.Equal("BySecond", 7L), NumberedSearch.In("BySecond", 8L, 7L, 6L),
        })
        {
            called.Expect(database, rows, [twoCodes], pages);
            called.Expect(database, rows, [anyCode, twoCodes], pages);
            called.Expect(database, rows, [NumberedSearch.Equal("ByCode", "none")], pages);
        }

        // Of those without a code, of which a unique index has any number.
        NumberedSearch.Equal("ByCode", null).Expect(database, rows, [NumberedSearch.In("ByFirst", (long)Rejected, (long)one, (long)(2 * Rejected))], pages);
    }

    [Fact]
    public async Task Owner_of_a_unique_value_that_a_condition_rejects_is_not_found_and_neither_is_the_next_entity()
    {
        Numbered[] rows = [.. Enumerable.Range(1, 5).Select(id => new Numbered { Id = id, First = id, Second = 7, Code = CodeOf(id) })];
        await using var database = await NumberedSchema.OpenAsync(rows);
        var owner = NumberedSearch.Equal("ByCode", CodeOf(3));
        (int, int?)[] pages = [(0, null), (0, 1), (1, 1)];

        owner.Expect(database, rows, [NumberedSearch.In("ByFirst", 1L, 2L, 4L, 5L)], pages);
        owner.Expect(database, rows, [NumberedSearch.Range("ByFirst", RangeEnd.Excluding(3L), null)], pages);
        owner.Expect(database, rows, [NumberedSearch.Equal("BySecond", 7L)], pages);
        Assert.Empty(database.Set<Numbered>().Index("ByCode").Find(owner.Key(), database.Set<Numbered>().Index("ByFirst").Condition(IndexKey.Equal(4L))));
    }

    [Fact]
    public async Task Condition_finds_a_null_by_an_exact_key_and_by_a_set_and_never_by_a_range()
    {
        await using var database = await NumberedSchema.OpenAsync(
        [
            new Numbered { Id = 1, First = 1, Code = "a" }, new Numbered { Id = 2, First = 2 }, new Numbered { Id = 3, First = 3, Code = "b" }, new Numbered { Id = 4, First = 4 },
        ]);

        Assert.Equal([2, 4], FoundByCode(database, IndexKey.Equal<string?>(null)));
        Assert.Equal([2, 3, 4], FoundByCode(database, IndexKey.In<string?>(["b", null])));
        Assert.Equal([1, 3], FoundByCode(database, IndexKey.All.Range(IndexBound.Inclusive("a"), null)));
        Assert.Equal([1], FoundByCode(database, IndexKey.All.Range(null, IndexBound.Exclusive("b"))));
        Assert.Equal([1, 2, 3, 4], FoundByCode(database, IndexKey.All));
    }

    // The nulls of a field lie behind its values, where such a range ends. A search compares the first five fields of a key
    // by other code than those after them, so the range stands in each of six.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Condition_by_a_range_without_an_upper_end_rejects_a_null_in_whichever_field_the_range_is(int fieldsBefore)
    {
        object[] lowest = [1, "a", 1L, "a", 1, "a"];
        await using var database = await TestDatabases.OpenMasterAsync(WideSchema.Schema);
        await WideSchema.InsertAsync(database, WideSchema.Rows);

        var before = fieldsBefore == 0 ? IndexKey.All : WideSchema.Key(lowest[..fieldsBefore], inEqual: 1);
        var condition = database.Set<Wide>().Index("BySix").Condition(before.Range(IndexBound.Inclusive(lowest[fieldsBefore]), null));
        var expected = WideSchema.Rows.Where(row => row.Values().Take(fieldsBefore).SequenceEqual(lowest.Take(fieldsBefore)) && row.Values()[fieldsBefore] is not null);

        Assert.Equal(expected.Select(row => row.Id), database.Set<Wide>().Index("ByFour").Find(IndexKey.All, condition).Select(row => row.Id).Order());
    }

    // The common part is longer than the first chunk of a stored text, which holds 65,504 bytes.
    [Fact]
    public async Task Condition_tells_long_texts_apart_that_differ_only_behind_their_first_chunk()
    {
        var common = new string('x', 70_000);
        await using var database = await NumberedSchema.OpenAsync(
            new[] { "", "a", "b", "c" }.Select((end, place) => new Numbered { Id = place + 1, First = place, Code = common + end }));

        Assert.Equal([3], FoundByCode(database, IndexKey.Equal(common + "b")));
        Assert.Empty(FoundByCode(database, IndexKey.Equal(common + "d")));
        Assert.Equal([2, 4], FoundByCode(database, IndexKey.In<string>([common + "c", common + "a"])));
        Assert.Equal([3, 4], FoundByCode(database, IndexKey.All.Range(IndexBound.Inclusive(common + "b"), null)));
        Assert.Equal([1, 2], FoundByCode(database, IndexKey.All.Range(null, IndexBound.Exclusive(common + "b"))));
        Assert.Equal([3], FoundByCode(database, IndexKey.All.Range(IndexBound.Exclusive(common + "a"), IndexBound.Inclusive(common + "b"))));
    }

    // A search binds the values of a set past the third place of a key one after the other, which must not be seen by another
    // search of the same condition.
    [Fact]
    public async Task One_condition_by_a_set_deep_in_a_wide_key_serves_the_searches_of_several_threads_at_once()
    {
        const int count = 400;
        await using var database = await TestDatabases.OpenMasterAsync(MoverSchema.Schema);

        for (var id = 1; id <= count; id++)
        {
            await database.Set<Mover>().InsertAsync(new Mover { Id = id, Group = id % 7, Tag = id % 2 == 0 ? "a" : "b", Number = id % 3 });
        }

        // Made by the index of one set object and used by that of another, as the conditions of an application are.
        var condition = database.Set<Mover>().Index("ByWide").Condition(MoverSchema.Constants.ThenIn([6, 0, 4, 2, 1]).ThenEqual("A").ThenEqual(1L));
        long[] expected = [.. Enumerable.Range(1, count).Where(id => id % 7 is 0 or 1 or 2 or 4 or 6 && id % 2 == 0 && id % 3 == 1).Select(id => (long)id)];

        var searches = Enumerable.Range(0, 4).Select(_ => OwnThread.Run(() =>
        {
            for (var search = 0; search < 40; search++)
            {
                Assert.Equal(expected, database.Set<Mover>().Index("ByGroup").Find(IndexKey.All, condition).Select(mover => mover.Id).Order());
            }
        }));

        await Task.WhenAll(searches).WaitAsync(TestWait.Bound);
    }

    private static IEnumerable<NumberedSearch> OfNumbers(string index) =>
    [
        NumberedSearch.Equal(index, -1L),
        NumberedSearch.Equal(index, 5L),
        NumberedSearch.In(index, 9L, long.MinValue, 0L, 9L, 5L),
        NumberedSearch.In(index),
        NumberedSearch.Range(index, RangeEnd.Including(-7L), RangeEnd.Excluding(1L)),
        NumberedSearch.Range(index, RangeEnd.Excluding(-1L), null),
        NumberedSearch.Range(index, null, RangeEnd.Including(long.MinValue)),
        NumberedSearch.All(index),
    ];

    private static IEnumerable<NumberedSearch> OfCodes() =>
    [
        NumberedSearch.Equal("ByCode", CodeOf(10)),
        NumberedSearch.Equal("ByCode", null),
        NumberedSearch.In("ByCode", CodeOf(50), null, "none", CodeOf(7)),
        NumberedSearch.Range("ByCode", RangeEnd.Excluding(CodeOf(20)), RangeEnd.Including(CodeOf(70))),
        NumberedSearch.All("ByCode"),
    ];

    // Of a search of every row by its first number, with a condition of its code.
    private static long[] FoundByCode(ILatticeDatabase database, IndexKey code)
    {
        var rows = database.Set<Numbered>();

        return [.. rows.Index("ByFirst").Find(IndexKey.All, rows.Index("ByCode").Condition(code)).Select(row => row.Id)];
    }

    private static string CodeOf(int id) => $"code {id:D4}";
}
