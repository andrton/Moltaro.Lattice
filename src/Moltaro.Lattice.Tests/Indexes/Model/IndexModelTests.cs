using Moltaro.Lattice.TestSupport.Indexes;
using Xunit.Sdk;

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
    public void Text_begins_with_another_by_the_rule_of_equality_over_as_many_characters_as_that_has()
    {
        object?[] words = ["scr", "Screw", "sc", "SCREEN", "scs", "crew", null];

        Assert.Equal(["scr"], Beginning("scr", words, IndexModel.Ordinal));
        Assert.Equal(["scr", "SCREEN", "Screw"], Beginning("scr", words, IndexModel.WithoutCase));
        Assert.Equal(["Screw", "SCREEN", "scr"], Beginning("SCR", words, IndexModel.WithoutCase, reverse: true));
        Assert.Empty(Beginning("STRASSE", ["straße", "Straße 7", "stras"], IndexModel.WithoutCase));
        Assert.Equal(["ſtart", "STOP"], Beginning("st", ["STOP", "ſtart", "s"], IndexModel.WithoutCase));
        Assert.Equal(["i", "Im"], Beginning("ı", ["Im", "i", "l"], IndexModel.WithoutCase));
    }

    [Fact]
    public void Every_text_and_no_null_begins_with_the_empty_text()
    {
        object?[] words = ["b", null, "", "a", null];

        Assert.Equal(["", "a", "b"], Beginning("", words, IndexModel.Ordinal));
        Assert.Equal(["b", "a", ""], Beginning("", words, IndexModel.WithoutCase, reverse: true));
    }

    // Nothing stands above every text that begins with one, and half of U+1F600 is no character, so not U+FFFD either.
    [Fact]
    public void Last_characters_follow_a_beginning_and_none_is_cut_in_two()
    {
        object?[] texts = ["b", "a\uFFFF\uFFFF", "a\U0010FFFF", "a", "a\uFFFF"];

        Assert.Equal(["a", "a\U0010FFFF", "a\uFFFF", "a\uFFFF\uFFFF"], Beginning("a", texts, IndexModel.Ordinal));
        Assert.Equal(["a\uFFFF", "a\uFFFF\uFFFF"], Beginning("A\uFFFF", texts, IndexModel.WithoutCase));
        Assert.Equal(["\uFFFDb"], Beginning("\uFFFD", ["\U0001F600", "\uFFFDb"], IndexModel.WithoutCase));
    }

    [Fact]
    public void Beginning_is_asked_of_the_part_after_the_leading_values_and_the_set_among_them()
    {
        var model = new IndexModel(IndexModel.ByValue, IndexModel.Ordinal);
        ModelEntry[] entries = [new(1, [1, "ab"]), new(2, [2, "ab"]), new(3, [1, "b"]), new(4, [1, null]), new(5, [3, "a"])];

        Assert.Equal([1L], Found(new ModelSearch([1], null, null, Reverse: false, "a")));
        Assert.Equal([2L, 1L], Found(new ModelSearch([new ModelSet([2, 1])], null, null, Reverse: true, "a")));
        Assert.Equal([1L, 3L], Found(new ModelSearch([1], null, null, Reverse: false, "")));

        IEnumerable<long> Found(ModelSearch search) => model.Answer(entries, search).Select(entry => entry.Id);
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

    // The entity 1 has the keys 1, 5 and 9, as an entity has in an index over the members of a collection.
    [Fact]
    public void Entity_of_several_keys_comes_once_at_the_first_that_matches_in_the_direction_of_the_search()
    {
        var model = new IndexModel(IndexModel.ByValue);
        ModelEntry[] entries = [new(1, [9]), new(2, [6]), new(1, [1]), new(3, [3]), new(1, [5]), new(3, [3])];

        Assert.Equal(["1: (1)", "3: (3)", "2: (6)"], Found(new ModelSearch([], null, null, Reverse: false)));
        Assert.Equal(["1: (9)", "2: (6)", "3: (3)"], Found(new ModelSearch([], null, null, Reverse: true)));
        Assert.Equal(["1: (5)", "2: (6)"], Found(new ModelSearch([], RangeEnd.Including(4), RangeEnd.Including(8), Reverse: false)));
        Assert.Equal(["3: (3)", "1: (5)"], Found(new ModelSearch([new ModelSet([5, 3])], null, null, Reverse: false)));
        Assert.Equal(["1: (1)"], Found(new ModelSearch([1], null, null, Reverse: true)));

        IEnumerable<string> Found(ModelSearch search) => model.Answer(entries, search).Select(entry => entry.ToString());
    }

    // The values of one key are those of one entry: neither key of the entity is (1, 20).
    [Fact]
    public void Values_of_one_search_are_compared_with_one_key_of_an_entity()
    {
        var model = new IndexModel(IndexModel.ByValue, IndexModel.ByValue);
        ModelEntry[] entries = [new(1, [1, 10]), new(1, [2, 20])];

        Assert.Empty(model.Answer(entries, new ModelSearch([1, 20], null, null, Reverse: false)));
        Assert.Empty(model.Answer(entries, new ModelSearch([1], RangeEnd.Excluding(10), null, Reverse: false)));
        Assert.Single(model.Answer(entries, new ModelSearch([2], RangeEnd.Excluding(10), null, Reverse: false)));
    }

    [Fact]
    public void Answer_with_an_entity_twice_in_place_of_another_of_its_key_is_not_that_of_the_model()
    {
        var model = new IndexModel(IndexModel.ByValue);
        ModelEntry[] expected = [new(1, [5]), new(2, [5])];

        model.Expect("In the other order", expected, [expected[1], expected[0]]);
        Assert.ThrowsAny<XunitException>(() => model.Expect("One of them twice", expected, [expected[0], expected[0]]));
    }

    // Each pair is one key of an index and two values to store.
    [Fact]
    public void Entity_with_another_spelling_of_its_value_is_not_as_it_was_stored()
    {
        (object Stored, object Returned)[] values = [(1.0m, 1.00m), (0.0, -0.0), (0f, -0f)];

        foreach (var (stored, returned) in values)
        {
            IndexModel.ExpectStored("The same", [new(1, [stored])], [new(1, [stored])]);
            Assert.ThrowsAny<XunitException>(() => IndexModel.ExpectStored("Another", [new(1, [stored])], [new(1, [returned])]));
        }
    }

    private static List<object?> Beginning(string beginning, object?[] values, IComparer<object> order, bool reverse = false) =>
        Answer(order, values, new ModelSearch([], null, null, reverse, beginning));

    // The values an index of one part finds.
    private static List<object?> Answer(IComparer<object> order, object?[] values, ModelSearch search) =>
        [.. new IndexModel(order).Answer(values.Select((value, place) => new ModelEntry(place, [value])), search).Select(entry => entry.Key[0])];
}
