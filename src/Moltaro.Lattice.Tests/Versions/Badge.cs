namespace Moltaro.Lattice.Tests.Versions;

// Bound to the entity type Badge of VersionNullabilityTests, whose version is the String field
// Stamp, which is not nullable.
internal sealed class Badge
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Stamp { get; set; } = "";
}
