namespace Moltaro.Lattice.TestSupport.Indexes;

// One search of an index as the model answers it (IndexModel): its leading parts, none for the whole index, each with one
// value or a set of them (ModelSet); a range on the part after them, either end open, or the beginning of its text; and the
// direction.
internal sealed record ModelSearch(IReadOnlyList<object?> Leading, RangeEnd? From, RangeEnd? To, bool Reverse, string? Beginning = null)
{
    public bool HasRange => From is not null || To is not null;

    public override string ToString()
    {
        var range = HasRange ? $" range {Show(From)} to {Show(To)}" : "";
        var beginning = Beginning is null ? "" : $" beginning with {ModelEntry.Show(Beginning)}";

        return $"({string.Join(", ", Leading.Select(ModelEntry.Show))}){range}{beginning}{(Reverse ? " in reverse" : "")}";
    }

    private static string Show(RangeEnd? end) =>
        end is null ? "open" : $"{(end.Inclusive ? "inclusive" : "exclusive")} {ModelEntry.Show(end.Value)}";
}
