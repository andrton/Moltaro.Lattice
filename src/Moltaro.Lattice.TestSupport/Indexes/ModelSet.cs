namespace Moltaro.Lattice.TestSupport.Indexes;

// A set of values at a leading place of a search of the model (ModelSearch): it matches what any of them matches.
internal sealed record ModelSet(IReadOnlyList<object?> Values)
{
    public override string ToString() => $"in [{string.Join(", ", Values.Select(ModelEntry.Show))}]";
}
