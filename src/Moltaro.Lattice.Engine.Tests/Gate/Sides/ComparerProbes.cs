using Moltaro.Lattice.Engine.Tests.Fixture;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// Reads that tell the comparers the schema declares, Ordinal text and compound keys compared by their
// parts in order, from the comparers a side might use instead: one that ignores case, one of a culture,
// and one that compares a compound key as its parts run together. The fixture's indexed text is lowercase
// ASCII with digits of fixed width, so the reads of the mix alone cannot tell them apart.
internal static class ComparerProbes
{
    public static IReadOnlyList<ReadRequest> All()
    {
        var setting = GeneratedRecords.Of(FixtureForms.Full, "Setting")[0];
        var section = (string)setting["Section"]!;
        var name = (string)setting["Name"]!;

        return
        [
            // Ignoring case would find user 1.
            Exact("User", "ByLogin", "USER-00000001", null),
            Exact("User", "ByEmail", "U00000001@EXAMPLE.TEST", null),

            // The parts of the first setting's key with one character moved from the first to the second:
            // run together they are the same text, compared by parts they are no key of the fixture.
            Exact("Setting", "BySectionAndName", section[..^1], section[^1..] + name),
            Range("User", "ByRegionAndLogin", "region-0", "1user-00000001"),

            // An uppercase leading key is no key of the fixture.
            Range("User", "ByRegionAndLogin", "REGION-01", "user-00000001"),
            Range("Setting", "BySectionAndName", "SECTION-01", null),

            // Ordinally an uppercase bound lies before every lowercase name: the first 20 names. Ignoring
            // case, or under a culture, it lies near the end.
            Range("Group", "ByName", null, "GROUP-09990"),
            Range("Role", "ByName", null, "Role-0995"),

            // Ordinally a non-ASCII character lies after every ASCII one: nothing, or only what follows.
            // Under a culture the accent weighs less than the letters after it.
            Range("Role", "ByName", null, "rôle-0001"),
            Range("Group", "ByName", null, "group-0999é"),
        ];
    }

    private static ReadRequest Exact(string entityType, string index, string first, string? second) =>
        new(ReadClassEnum.ExactIndex, entityType, null, index, first, second, null, false);

    private static ReadRequest Range(string entityType, string index, string? first, string? from) =>
        new(ReadClassEnum.Range, entityType, null, index, first, null, from, false);
}
