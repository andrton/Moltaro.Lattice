namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// An entity with a nullable field of every type an index can hold, two that are never null, and an owned value that can be
// absent. EveryField names its fields.
internal sealed class EveryEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public bool? Boolean { get; set; }

    public sbyte? Int8 { get; set; }

    public byte? UInt8 { get; set; }

    public short? Int16 { get; set; }

    public ushort? UInt16 { get; set; }

    public int? Int32 { get; set; }

    public uint? UInt32 { get; set; }

    public long? Int64 { get; set; }

    public ulong? UInt64 { get; set; }

    public float? Float32 { get; set; }

    public double? Float64 { get; set; }

    public decimal? Decimal { get; set; }

    public Guid? Guid { get; set; }

    public DateTimeOffset? DateTimeOffset { get; set; }

    public DateOnly? DateOnly { get; set; }

    public TimeOnly? TimeOnly { get; set; }

    public TimeSpan? TimeSpan { get; set; }

    public short? Level { get; set; }

    public ulong? Wide { get; set; }

    public string? Exact { get; set; }

    public string? Folded { get; set; }

    public string? Region { get; set; }

    public PrimaryKey? Depot { get; set; }

    public long? Owner { get; set; }

    public EveryHome? Home { get; set; }

    public int Count { get; set; }

    public string Label { get; set; } = "";
}
