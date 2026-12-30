namespace Moltaro.Lattice.Tests.Indexes.WideKeys;

// Where a further value cannot stand in a key, refused when the key is made (IndexKey): a range ends a key, and the
// default of IndexKey is no key.
public sealed class RefusedValueTests
{
    [Fact]
    public void Value_after_a_range_is_InvalidOperationException_whatever_the_key_holds()
    {
        var from = IndexBound.Inclusive(1);

        foreach (var ranged in new[] { IndexKey.All.Range(from, null), IndexKey.Equal("EU").Range(null, from), IndexKey.Equal(1, 2, 3, 4).Range(from, from) })
        {
            Assert.Throws<InvalidOperationException>(() => ranged.ThenEqual("a"));
            Assert.Throws<InvalidOperationException>(() => ranged.ThenEqual<string?>(null));
        }
    }

    [Fact]
    public void Value_added_to_the_default_key_is_InvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() => default(IndexKey).ThenEqual(1));
        Assert.Throws<InvalidOperationException>(() => default(IndexKey).ThenEqual<int?>(null));
    }
}
