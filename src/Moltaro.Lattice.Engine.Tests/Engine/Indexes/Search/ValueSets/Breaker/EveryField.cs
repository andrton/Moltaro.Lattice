using Moltaro.Lattice.TestSupport.Text;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// A field of EveryEntity as the model knows it: how an index declares it, whether an entity can have no value there, the
// values to choose from, the ends of the type among them, their order, and another spelling of a value that the comparison
// of the field holds equal.
internal sealed record EveryField(string Name, string Path, bool Nullable, object[] Pool, Comparison<object> Order, Func<object, Random, object> Respell)
{
    private const string LongText = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly DateTimeOffset Noon = new(2026, 5, 4, 12, 0, 0, TimeSpan.Zero);

    // The longest text a step compares as bytes has 256 of them, and the longest one an entry holds itself 64.
    private static readonly object[] Texts =
    [
        "", "a", "A", "b", "é", "\uE000", "\uFFFD", "\U0001F600", LongText, LongText + "x",
        string.Concat(Enumerable.Repeat(LongText, 4)), string.Concat(Enumerable.Repeat(LongText, 4)) + "é", string.Concat(Enumerable.Repeat(LongText, 9)) + "b",
    ];

    public static IReadOnlyList<EveryField> All { get; } =
    [
        Of("Boolean", 2, [false, true], ByValue<bool>, Same),
        Of("Int8", 3, [sbyte.MinValue, (sbyte)-1, (sbyte)0, sbyte.MaxValue], ByValue<sbyte>, OtherWidth),
        Of("UInt8", 4, [byte.MinValue, (byte)1, (byte)200, byte.MaxValue], ByValue<byte>, OtherWidth),
        Of("Int16", 5, [short.MinValue, (short)-300, (short)5, short.MaxValue], ByValue<short>, OtherWidth),
        Of("UInt16", 6, [ushort.MinValue, (ushort)255, (ushort)256, ushort.MaxValue], ByValue<ushort>, OtherWidth),
        Of("Int32", 7, [int.MinValue, -1, 0, 1, int.MaxValue], ByValue<int>, OtherWidth),
        Of("UInt32", 8, [uint.MinValue, 1u, 0x80000000u, uint.MaxValue], ByValue<uint>, OtherWidth),
        Of("Int64", 9, [long.MinValue, -1L, 0L, 256L, long.MaxValue], ByValue<long>, OtherWidth),
        Of("UInt64", 10, [ulong.MinValue, 1ul, 1ul << 63, ulong.MaxValue], ByValue<ulong>, OtherWidth),
        Of("Float32", 11, [float.NaN, float.NegativeInfinity, -1.5f, 0f, float.Epsilon, float.MaxValue, float.PositiveInfinity], ByValue<float>, OtherSingle),
        Of("Float64", 12, [double.NaN, double.NegativeInfinity, -1.5, 0.0, double.Epsilon, 0.1, 3.0, double.PositiveInfinity], ByValue<double>, OtherDouble),
        Of("Decimal", 13, [decimal.MinValue, -1.5m, 0m, 1m, 1.01m, decimal.MaxValue], ByValue<decimal>, OtherDecimal),
        Of("Guid", 14,
            [
                Guid.Empty, new Guid("00000001-0000-0000-0000-000000000000"), new Guid("01000000-0000-0000-0000-000000000000"),
                new Guid("00000000-0000-0000-0000-000000000001"), new Guid("80000000-0000-0000-0000-000000000000"), Guid.AllBitsSet,
            ], ByValue<Guid>, Same),
        Of("DateTimeOffset", 15, [DateTimeOffset.MinValue, Noon, Noon.AddTicks(1), DateTimeOffset.MaxValue], ByInstant, OtherOffset),
        Of("DateOnly", 16, [DateOnly.MinValue, new DateOnly(2026, 5, 4), DateOnly.MaxValue], ByValue<DateOnly>, Same),
        Of("TimeOnly", 17, [TimeOnly.MinValue, new TimeOnly(12, 0), TimeOnly.MaxValue], ByValue<TimeOnly>, Same),
        Of("TimeSpan", 18, [TimeSpan.MinValue, TimeSpan.FromTicks(-1), TimeSpan.Zero, TimeSpan.MaxValue], ByValue<TimeSpan>, Same),
        Of("Level", 19, [(short)-300, (short)-2, (short)5, (short)300], ByValue<short>, OtherWidth),
        Of("Wide", 20, [1ul, (1ul << 63) + 5, ulong.MaxValue], ByValue<ulong>, OtherWidth),
        Of("Exact", 21, Texts, ByCodeUnits, Same),
        Of("Folded", 22, Texts, WithoutCase, OtherCase),
        Of("Region", 23, Texts, WithoutCase, OtherCase),
        Of("Depot", 24,
            [
                PrimaryKey.Create("", 0), PrimaryKey.Create("a", int.MinValue), PrimaryKey.Create("a", 5), PrimaryKey.Create("\uFFFD", -1),
                PrimaryKey.Create("\U0001F600", 5), PrimaryKey.Create(LongText + "x", int.MaxValue),
            ], ByDepot, OtherDepot),
        Of("Owner", 25, [long.MinValue, 0L, 7L], ByValue<long>, OtherWidth),
        new("Home.City", "[26, 1]", Nullable: true, Texts, ByCodeUnits, Same),
        new("Home.Zip", "[26, 2]", Nullable: true, [int.MinValue, 0, 7], ByValue<int>, OtherWidth),
        new("Count", "27", Nullable: false, [-1, 0, 1], ByValue<int>, OtherWidth),
        new("Label", "28", Nullable: false, Texts, ByCodeUnits, Same),
    ];

    // The order of two values of the field: a null after every value, and equal to a null.
    public int Compare(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return (left is null).CompareTo(right is null);
        }

        return Math.Sign(Order(left, right));
    }

    public override string ToString() => Name;

    private static EveryField Of(string name, int id, object[] pool, Comparison<object> order, Func<object, Random, object> respell) =>
        new(name, id.ToString(System.Globalization.CultureInfo.InvariantCulture), Nullable: true, pool, order, respell);

    private static int ByValue<T>(object left, object right)
        where T : IComparable<T> => ((T)left).CompareTo((T)right);

    private static int ByInstant(object left, object right) => ((DateTimeOffset)left).UtcTicks.CompareTo(((DateTimeOffset)right).UtcTicks);

    private static int ByCodeUnits(object left, object right) => string.CompareOrdinal((string)left, (string)right);

    private static int WithoutCase(object left, object right) => string.CompareOrdinal(CaseRule.ToUpper((string)left), CaseRule.ToUpper((string)right));

    private static int ByDepot(object left, object right)
    {
        var (one, other) = ((PrimaryKey)left, (PrimaryKey)right);
        var names = WithoutCase(one.Get<string>(0), other.Get<string>(0));

        return names != 0 ? names : one.Get<int>(1).CompareTo(other.Get<int>(1));
    }

    private static object Same(object value, Random random) => value;

    private static object OtherWidth(object value, Random random)
    {
        Int128 number = value switch
        {
            sbyte held => held,
            byte held => held,
            short held => held,
            ushort held => held,
            int held => held,
            uint held => held,
            long held => held,
            _ => (ulong)value,
        };
        List<object> forms = [value];

        if (number >= int.MinValue && number <= int.MaxValue)
        {
            forms.Add((int)number);
        }

        if (number >= long.MinValue && number <= long.MaxValue)
        {
            forms.Add((long)number);
        }

        if (number >= 0)
        {
            forms.Add((ulong)number);
        }

        return forms[random.Next(forms.Count)];
    }

    private static object OtherSingle(object value, Random random)
    {
        var number = (float)value;

        if (float.IsNaN(number))
        {
            return random.Next(2) == 0 ? (object)BitConverter.Int32BitsToSingle(0x7FC0_0001) : double.NaN;
        }

        if (number == 0)
        {
            return random.Next(2) == 0 ? (object)-0f : 0;
        }

        return random.Next(2) == 0 ? (object)number : (double)number;
    }

    private static object OtherDouble(object value, Random random)
    {
        var number = (double)value;

        if (double.IsNaN(number))
        {
            return random.Next(2) == 0 ? (object)BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0001) : float.NaN;
        }

        if (number == 0)
        {
            return random.Next(2) == 0 ? (object)-0.0 : 0L;
        }

        if (number != 3.0)
        {
            return value;
        }

        return random.Next(2) == 0 ? (object)3 : 3f;
    }

    private static object OtherDecimal(object value, Random random)
    {
        var number = (decimal)value;

        if (Math.Abs(number) > 1000)
        {
            return value;
        }

        return number == decimal.Truncate(number) && random.Next(2) == 0 ? (object)(long)number : number * 1.000m;
    }

    private static object OtherOffset(object value, Random random)
    {
        var instant = (DateTimeOffset)value;

        return instant.Year is 1 or 9999 ? value : instant.ToOffset(TimeSpan.FromHours(random.Next(-5, 6)));
    }

    private static object OtherCase(object value, Random random) =>
        string.Concat(((string)value).Select(unit => random.Next(2) == 0 ? char.ToUpperInvariant(unit) : char.ToLowerInvariant(unit)));

    private static object OtherDepot(object value, Random random)
    {
        var depot = (PrimaryKey)value;

        return PrimaryKey.Create((string)OtherCase(depot.Get<string>(0), random), (long)depot.Get<int>(1));
    }
}
