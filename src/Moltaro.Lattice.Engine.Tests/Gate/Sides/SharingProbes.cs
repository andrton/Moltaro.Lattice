using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Fixture;

namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// For every value of every shared text of the fixture, the first two roots that hold it: each of the 16
// Regions of the users and Sections of the settings and each of the 64 permissions of the roles, which
// are Dictionary text, and each of the 16 keys and 16 values of the options of the settings, the Plain
// values that repeat. The roots are found in the generated records, independently of any side.
internal static class SharingProbes
{
    public static IReadOnlyList<SharingProbe> All()
    {
        List<SharingProbe> probes = [];

        probes.AddRange(Pairs("User", "Id", "Region", user => [(string)user["Region"]!]));
        probes.AddRange(Pairs("Setting", "Key", "Section", setting => [(string)setting["Section"]!]));
        probes.AddRange(Pairs("Role", "Id", "Permissions", role => (IEnumerable<string>)role["Permissions"]!));
        probes.AddRange(Pairs("Setting", "Key", "Options", setting => Options(setting).Select(option => option.Key)));
        probes.AddRange(Pairs("Setting", "Key", "Options", setting => Options(setting).Select(option => option.Value)));

        return probes;
    }

    // For each text the values of a root give, the first two roots of the type that hold it.
    private static IEnumerable<SharingProbe> Pairs(string entityType, string keyField, string field, Func<LatticeRecord, IEnumerable<string>> texts)
    {
        var first = new Dictionary<string, object>(StringComparer.Ordinal);
        var pairs = new Dictionary<string, SharingProbe>(StringComparer.Ordinal);

        foreach (var record in GeneratedRecords.Of(FixtureForms.Full, entityType))
        {
            var key = record[keyField]!;

            foreach (var text in texts(record))
            {
                if (!first.TryAdd(text, key) && !pairs.ContainsKey(text))
                {
                    pairs.Add(text, new SharingProbe(entityType, first[text], key, field, text));
                }
            }
        }

        return pairs.Values.OrderBy(probe => probe.Text, StringComparer.Ordinal);
    }

    private static IEnumerable<KeyValuePair<string, string>> Options(LatticeRecord setting) =>
        (IEnumerable<KeyValuePair<string, string>>)setting["Options"]!;
}
