namespace Moltaro.Lattice.Tests.Versions;

// Bound to the entity type Ledger of VersionSchema, whose version is the Int64 field Version.
internal sealed class Ledger
{
    public long Id { get; set; }

    public string Name { get; set; } = "";

    public long Version { get; set; }
}
