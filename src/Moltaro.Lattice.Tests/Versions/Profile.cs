namespace Moltaro.Lattice.Tests.Versions;

// Bound to the entity type Profile of VersionSchema, whose version is the String field
// ConcurrencyStamp.
internal sealed class Profile
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string? ConcurrencyStamp { get; set; }
}
