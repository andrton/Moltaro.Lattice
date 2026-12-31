namespace Moltaro.Lattice.TestSupport.Indexes.EveryType;

// An index over fields of EveryEntity.
internal sealed record EveryIndex(string Name, IReadOnlyList<EveryField> Fields, bool Unique)
{
    public IndexModel Model { get; } = new([.. Fields.Select(field => field.Order)]);

    public object?[] KeyOf(EveryRow row) => [.. Fields.Select(field => row[field])];

    public override string ToString() => $"{Name}{(Unique ? ", unique," : "")} ({string.Join(", ", Fields)})";
}
