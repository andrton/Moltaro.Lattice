using Moltaro.Lattice.Tests.Indexes.Walk;

namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// The rows of the searches by a set of values: every combination of a few values of the fields A to D of Row, a
// null among them, each once. So every search has matches, no two rows share a whole key, and the order of
// ByABCD has no ties. Between two values of a set that leaves one out lie the rows that hold it.
internal static class GridRows
{
    public static IReadOnlyList<Row> All { get; } = Generate();

    private static List<Row> Generate()
    {
        var rows = new List<Row>();

        foreach (var a in new int?[] { 2, null, 1, 3 })
        {
            foreach (var b in new[] { "b", null, "c", "a" })
            {
                foreach (var c in new long?[] { 3, 1, null, 2 })
                {
                    foreach (var d in new[] { null, "y", "x" })
                    {
                        rows.Add(WalkRows.Of(rows.Count + 1, a, b, c, d));
                    }
                }
            }
        }

        return rows;
    }
}
