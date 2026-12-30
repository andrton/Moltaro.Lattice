using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// Where a set of values cannot stand in a key, refused when the key is made (IndexKey): a range ends a key, and
// the default of IndexKey is no key.
public sealed class RefusedSetTests
{
    [Fact]
    public void Set_after_a_range_is_InvalidOperationException()
    {
        var ranged = IndexKey.Equal("EU").Range(IndexBound.Inclusive(1), null);
        var rangedWhole = IndexKey.All.Range(null, IndexBound.Exclusive(9));

        Assert.Throws<InvalidOperationException>(() => ranged.ThenIn([1, 2]));
        Assert.Throws<InvalidOperationException>(() => rangedWhole.ThenIn(["a"]));
        Assert.Throws<InvalidOperationException>(() => rangedWhole.ThenIn<int>([]));
    }

    [Fact]
    public void Set_added_to_the_default_key_is_InvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() => default(IndexKey).ThenIn([1, 2]));
        Assert.Throws<InvalidOperationException>(() => default(IndexKey).ThenIn<string>([]));
    }

    // With params, a List given for the values would compile as a set of one value, the list.
    [Theory]
    [InlineData(nameof(IndexKey.In))]
    [InlineData(nameof(IndexKey.ThenIn))]
    public void Values_of_a_set_are_one_span_and_never_the_elements_of_a_call(string method)
    {
        var values = Assert.Single(typeof(IndexKey).GetMethod(method)!.GetParameters());

        Assert.Equal(typeof(ReadOnlySpan<>), values.ParameterType.GetGenericTypeDefinition());
        Assert.False(values.IsDefined(typeof(ParamCollectionAttribute), inherit: false));
    }
}
