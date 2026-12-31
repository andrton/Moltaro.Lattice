using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Tests.Indexes.Model;

// The model every answer of an index is held against (IndexModel), held itself against answers written out: a rule it had
// wrong would otherwise be wrong in every test that uses it.
public sealed class IndexModelTests
{
    [Fact]
    public void Null_comes_after_every_value_and_first_in_reverse_and_lies_in_no_range()
    {
        object?[] numbers = [2, null, -1];

        Assert.Equal([-1, 2, null], Answer(IndexModel.ByValue, numbers, new ModelSearch([], null, null, Reverse: false)));
        Assert.Equal([null, 2, -1], Answer(IndexModel.ByValue, numbers, new ModelSearch([], null, null, Reverse: true)));
        Assert.Equal([2], Answer(IndexModel.ByValue, numbers, new ModelSearch([], RangeEnd.Including(0), null, Reverse: false)));
        Assert.Equal([-1], Answer(IndexModel.ByValue, numbers, new ModelSearch([], null, RangeEnd.Including(0), Reverse: false)));
    }

    // U+1F600 is two code units, of which the first comes before U+FF5E, and the underscore lies between the two cases.
    [Fact]
    public void Text_is_ordered_by_its_code_units_and_without_case_by_those_of_its_uppercase()
    {
        object?[] texts = ["～", "a", "_", "\U0001F600", "B", ""];
        var whole = new ModelSearch([], null, null, Reverse: false);

        Assert.Equal(["", "B", "_", "a", "\U0001F600", "～"], Answer(IndexModel.ByValue, texts, whole));
        Assert.Equal(["", "B", "_", "a", "\U0001F600", "～"], Answer(IndexModel.Ordinal, texts, whole));
        Assert.Equal(["", "a", "B", "_", "\U0001F600", "～"], Answer(IndexModel.WithoutCase, texts, whole));
        Assert.Empty(Answer(IndexModel.Ordinal, texts, new ModelSearch(["A"], null, null, Reverse: false)));
        Assert.Equal(["a"], Answer(IndexModel.WithoutCase, texts, new ModelSearch(["A"], null, null, Reverse: false)));
    }

    [Fact]
    public void Exclusive_end_leaves_its_value_out_of_the_range_and_an_inclusive_one_does_not()
    {
        object?[] numbers = [1, 2, 3, 4];

        Assert.Equal([2, 3], Answer(IndexModel.ByValue, numbers, new ModelSearch([], RangeEnd.Excluding(1), RangeEnd.Excluding(4), Reverse: false)));
        Assert.Equal([1, 2, 3, 4], Answer(IndexModel.ByValue, numbers, new ModelSearch([], RangeEnd.Including(1), RangeEnd.Including(4), Reverse: false)));
    }

    [Fact]
    public void Set_matches_any_of_its_values_beside_the_other_parts_of_the_key()
    {
        var model = new IndexModel(IndexModel.ByValue, IndexModel.ByValue);
        ModelEntry[] entries = [new(1, [1, null]), new(2, [2, 7]), new(3, [1, 8]), new(4, [1, 7]), new(5, [1, 9])];

        var ofSecond = model.Answer(entries, new ModelSearch([1, new ModelSet([9, null, 7, 9])], null, null, Reverse: false));
        var ofFirst = model.Answer(entries, new ModelSearch([new ModelSet([3, 2, 1])], RangeEnd.Including(7), RangeEnd.Excluding(9), Reverse: true));

        Assert.Equal([4L, 5L, 1L], ofSecond.Select(entry => entry.Id));
        Assert.Equal([2L, 3L, 4L], ofFirst.Select(entry => entry.Id));
        Assert.Empty(model.Answer(entries, new ModelSearch([new ModelSet([])], null, null, Reverse: false)));
    }

    // The values an index of one part finds.
    private static List<object?> Answer(IComparer<object> order, object?[] values, ModelSearch search) =>
        [.. new IndexModel(order).Answer(values.Select((value, place) => new ModelEntry(place, [value])), search).Select(entry => entry.Key[0])];
}
