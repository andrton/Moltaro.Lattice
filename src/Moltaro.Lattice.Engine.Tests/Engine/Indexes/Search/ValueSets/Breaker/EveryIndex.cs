namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// An index over fields of EveryEntity.
internal sealed record EveryIndex(string Name, IReadOnlyList<EveryField> Fields, bool Unique)
{
    public override string ToString() => $"{Name}{(Unique ? ", unique," : "")} ({string.Join(", ", Fields)})";
}
