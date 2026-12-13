namespace Moltaro.Lattice.Tests.Keys;

public sealed class PrimaryKeyTests
{
    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void The_default_key_is_empty_and_neither_it_nor_an_incomplete_key_can_supply_an_identity()
    {
        var empty = default(PrimaryKey);
        Assert.Equal(0, empty.Count);
        Assert.True(empty.Equals(default(PrimaryKey)));
        Assert.True(empty.Equals((object)default(PrimaryKey)));
        Assert.False(empty.Equals(null));
        Assert.False(empty.Equals(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => empty.Get<int>(0));
        Assert.Throws<ArgumentException>(() => PrimaryKey.Create());
        Assert.Throws<ArgumentException>(() => PrimaryKey.Create(1));

        for (var index = 0; index < 5; index++)
        {
            LatticeKeyPart[] parts = [1, 2, 3, 4, 5];
            parts[index] = default;
            Assert.Throws<ArgumentException>(() => PrimaryKey.Create(parts));
            Assert.Throws<ArgumentNullException>(() => parts[index] = (string)null!);
            Assert.Throws<ArgumentNullException>(() => parts[index] = LatticeKeyPart.From(null!));
        }

        foreach (var value in new object[] { 1m, 1d, 1f, 'a', true, (Int128)1, DayOfWeek.Monday, new object(), empty })
        {
            Assert.Throws<ArgumentException>(() => LatticeKeyPart.From(value));
        }
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void Implicit_and_boxed_parts_preserve_the_exact_CLR_type_and_value()
    {
        var id = Guid.NewGuid();
        var key = PrimaryKey.Create(sbyte.MinValue, byte.MaxValue, short.MinValue, ushort.MaxValue,
            int.MinValue, uint.MaxValue, long.MinValue, ulong.MaxValue, "A\0B", id);

        object[] values = [sbyte.MinValue, byte.MaxValue, short.MinValue, ushort.MaxValue,
            int.MinValue, uint.MaxValue, long.MinValue, ulong.MaxValue, "A\0B", id];
        var boxed = PrimaryKey.Create(values.Select(LatticeKeyPart.From).ToArray());
        Assert.Equal(values.Length, key.Count);
        Assert.Equal(key, boxed);
        Assert.Equal(sbyte.MinValue, boxed.Get<sbyte>(0));
        Assert.Equal(byte.MaxValue, boxed.Get<byte>(1));
        Assert.Equal(short.MinValue, boxed.Get<short>(2));
        Assert.Equal(ushort.MaxValue, boxed.Get<ushort>(3));
        Assert.Equal(int.MinValue, boxed.Get<int>(4));
        Assert.Equal(uint.MaxValue, boxed.Get<uint>(5));
        Assert.Equal(long.MinValue, boxed.Get<long>(6));
        Assert.Equal(ulong.MaxValue, boxed.Get<ulong>(7));
        Assert.Equal("A\0B", boxed.Get<string>(8));
        Assert.Equal(id, boxed.Get<Guid>(9));
        Assert.Throws<InvalidCastException>(() => boxed.Get<short>(0));
        Assert.Throws<InvalidCastException>(() => boxed.Get<object>(8));
        Assert.Throws<InvalidCastException>(() => boxed.Get<Guid?>(9));
        Assert.Throws<ArgumentOutOfRangeException>(() => boxed.Get<int>(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => boxed.Get<int>(10));
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(33)]
    public void A_key_owns_its_parts_and_compares_all_of_them_in_order_across_threads(int count)
    {
        LatticeKeyPart[] parts = Enumerable.Range(0, count).Select(i => (LatticeKeyPart)i).ToArray();
        parts[^1] = "last";
        var key = PrimaryKey.Create(parts);
        var copy = PrimaryKey.Create(parts.ToArray());
        Assert.Equal(count, key.Count);
        Assert.NotEqual(default, key);
        for (var i = 0; i < count; i++)
        {
            var original = parts[i];
            parts[i] = -1;
            Assert.NotEqual(key, PrimaryKey.Create(parts));
            parts[i] = original;
        }

        Array.Reverse(parts);
        Assert.NotEqual(key, PrimaryKey.Create(parts));
        Array.Reverse(parts);
        parts[^1] = "LAST";
        Assert.NotEqual(key, PrimaryKey.Create(parts));
        parts[^1] = new string("last".AsSpan());
        parts[0] = 0L;
        Assert.NotEqual(key, PrimaryKey.Create(parts));
        parts[0] = 0;
        var equal = PrimaryKey.Create(parts);
        Array.Clear(parts);

        Parallel.For(0, 32, _ =>
        {
            Assert.True(key.Equals((object)equal));
            Assert.Equal(copy, equal);
            Assert.Equal(copy.GetHashCode(), key.GetHashCode());
            Assert.Equal(0, key.Get<int>(0));
            Assert.Equal("last", key.Get<string>(count - 1));
        });
    }
}
