namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// The owned value of EveryEntity: its City is never null, and an index over it holds a null where the whole value is absent.
internal sealed class EveryHome
{
    public string City { get; set; } = "";

    public int? Zip { get; set; }
}
