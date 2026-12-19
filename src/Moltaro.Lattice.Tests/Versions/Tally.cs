namespace Moltaro.Lattice.Tests.Versions;

// Bound to the entity type Tally of VersionNullabilityTests, whose version is the nullable Int64
// field Version.
internal sealed class Tally
{
    public long Id { get; set; }

    public string Name { get; set; } = "";

    public long? Version { get; set; }
}
