using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Workload;

// The values of the full form of the reference fixture that the generators of the reads draw from, by
// identity: the Region of each user and the Section of each setting, which the fixture draws at random,
// and the formats of the text that its identities give. Taken once from the generated records, so that a
// read names only what the fixture holds without the generator of the reads repeating the draws of the
// fixture. It is static on purpose: it is filled once, under the lock of Lazy, and never changes.
internal sealed class FixtureIndexValues
{
    private static readonly Lazy<FixtureIndexValues> Shared = new(() => new FixtureIndexValues());

    // The index of the Region of each user and of the Section of each setting in its value set, by
    // identity from 1 at position 0.
    private readonly byte[] _regions = new byte[FixtureRecords.Users];

    private readonly byte[] _sections = new byte[FixtureRecords.Settings];

    private FixtureIndexValues()
    {
        var schema = LatticeSchema.Compile(ReferenceFixture.SchemaJson);
        var users = 0;
        var settings = 0;

        foreach (var record in ReferenceFixture.Generate(schema))
        {
            switch (record.EntityType.Name)
            {
                case "User":
                    _regions[users++] = NumberOf((string)record["Region"]!);
                    break;
                case "Setting":
                    _sections[settings++] = NumberOf((string)record["Section"]!);
                    break;
            }
        }
    }

    public static FixtureIndexValues Of => Shared.Value;

    public static string Login(long user) => FormattableString.Invariant($"user-{user:D8}");

    public static string Email(long user) => FormattableString.Invariant($"u{user:D8}@example.test");

    public static string GroupName(long group) => FormattableString.Invariant($"group-{group:D5}");

    public static string RoleName(long role) => FormattableString.Invariant($"role-{role:D4}");

    public static string SettingKey(long setting) => FormattableString.Invariant($"setting-{setting:D5}");

    public static string SettingName(long setting) => FormattableString.Invariant($"key-{setting:D5}");

    public string Region(long user) => FormattableString.Invariant($"region-{_regions[user - 1]:D2}");

    public string Section(long setting) => FormattableString.Invariant($"section-{_sections[setting - 1]:D2}");

    // The number of a value of a set of 16, region-01 to region-16 or section-01 to section-16.
    private static byte NumberOf(string value) => byte.Parse(value.AsSpan(value.Length - 2), provider: null);
}
