namespace Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

// Bound to the entity type "Numbered" of NumberedSchema.
internal sealed class Numbered
{
    public long Id { get; set; }

    public long First { get; set; }

    public long Second { get; set; }

    public string? Code { get; set; }
}
