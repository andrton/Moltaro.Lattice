using System.Globalization;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;

// The figures of the scenarios of this folder as a report gives them.
internal static class MembersFigures
{
    public static string Form(bool indexed) => indexed ? "with the three indexes" : "without the three indexes";

    public static string Mebibytes(long bytes) => (bytes / (1024.0 * 1024.0)).ToString("F2", CultureInfo.InvariantCulture);

    public static string Milliseconds(TimeSpan elapsed) => elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);

    public static string Spread(IEnumerable<TimeSpan> measured)
    {
        var sorted = measured.Order().ToList();

        return $"min {Milliseconds(sorted[0])} ms, median {Milliseconds(sorted[sorted.Count / 2])} ms, max {Milliseconds(sorted[^1])} ms over {sorted.Count}";
    }
}
