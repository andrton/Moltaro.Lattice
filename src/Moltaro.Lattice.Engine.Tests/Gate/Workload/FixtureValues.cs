using Moltaro.Lattice.Engine.Tests.Fixture;

namespace Moltaro.Lattice.Engine.Tests.Gate.Workload;

// The keys and the indexed values the full form of the reference fixture holds, taken from its generated
// records, so that a test can say whether a read names something the fixture has, independently of the
// generator of the reads. Filled once, like GeneratedRecords, and never changed.
internal sealed class FixtureValues
{
    private static readonly Lazy<FixtureValues> Shared = new(() => new FixtureValues());

    private FixtureValues()
    {
        foreach (var user in GeneratedRecords.Of(FixtureForms.Full, "User"))
        {
            UserIds.Add((long)user["Id"]!);
            Logins.Add((string)user["Login"]!);
            Emails.Add((string)user["Email"]!);
            Regions.Add((string)user["Region"]!);
            RegionLogins.Add(((string)user["Region"]!, (string)user["Login"]!));
        }

        foreach (var group in GeneratedRecords.Of(FixtureForms.Full, "Group"))
        {
            GroupIds.Add((long)group["Id"]!);
            GroupNames.Add((string)group["Name"]!);
        }

        foreach (var role in GeneratedRecords.Of(FixtureForms.Full, "Role"))
        {
            RoleIds.Add((long)role["Id"]!);
            RoleNames.Add((string)role["Name"]!);
        }

        foreach (var setting in GeneratedRecords.Of(FixtureForms.Full, "Setting"))
        {
            SettingKeys.Add((string)setting["Key"]!);
            Sections.Add((string)setting["Section"]!);
            SectionNames.Add(((string)setting["Section"]!, (string)setting["Name"]!));
        }
    }

    public static FixtureValues Of => Shared.Value;

    public HashSet<long> UserIds { get; } = [];

    public HashSet<string> Logins { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Emails { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Regions { get; } = new(StringComparer.Ordinal);

    public HashSet<(string Region, string Login)> RegionLogins { get; } = [];

    public HashSet<long> GroupIds { get; } = [];

    public HashSet<string> GroupNames { get; } = new(StringComparer.Ordinal);

    public HashSet<long> RoleIds { get; } = [];

    public HashSet<string> RoleNames { get; } = new(StringComparer.Ordinal);

    public HashSet<string> SettingKeys { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Sections { get; } = new(StringComparer.Ordinal);

    public HashSet<(string Section, string Name)> SectionNames { get; } = [];

    // Whether an entity of the type has the primary key.
    public bool HasKey(string entityType, object? key) => entityType switch
    {
        "User" => key is long id && UserIds.Contains(id),
        "Group" => key is long id && GroupIds.Contains(id),
        "Role" => key is long id && RoleIds.Contains(id),
        "Setting" => key is string text && SettingKeys.Contains(text),
        _ => false,
    };

    // Whether the key is of the type of the primary key of the entity type.
    public static bool IsKeyOf(string entityType, object? key) =>
        entityType == "Setting" ? key is string : key is long;
}
