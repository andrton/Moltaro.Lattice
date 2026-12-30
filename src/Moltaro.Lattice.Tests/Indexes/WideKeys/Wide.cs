namespace Moltaro.Lattice.Tests.Indexes.WideKeys;

// Bound to the entity type "Wide" of WideSchema.
internal sealed class Wide
{
    public long Id { get; set; }

    public int? A { get; set; }

    public string? B { get; set; }

    public long? C { get; set; }

    public string? D { get; set; }

    public int? E { get; set; }

    public string? F { get; set; }

    // The values of the fields A to F, in the order of the indexes.
    public object?[] Values() => [A, B, C, D, E, F];
}
