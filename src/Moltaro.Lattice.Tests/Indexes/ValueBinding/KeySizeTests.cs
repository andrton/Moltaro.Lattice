using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.Tests.Indexes.ValueBinding;

// A key and a bound are small values (IndexKey), in a 64-bit process. A value of a key is 32 bytes: its bits, a reference,
// its type and the type a null was given as, which lies in the padding. A bound is one value and whether it is inclusive. A
// key is four values, two optional bounds, their count, and three flags that lie in the padding: whether a factory made it,
// whether one of its values is a set and whether it asks for the beginning of a text.
public sealed class KeySizeTests
{
    [Fact]
    public void Index_key_and_bound_keep_the_size_of_a_value_with_a_null_that_has_a_type()
    {
        Assert.Equal(8, IntPtr.Size);
        Assert.Equal(40, Unsafe.SizeOf<IndexBound>());
        Assert.Equal(232, Unsafe.SizeOf<IndexKey>());
    }
}
