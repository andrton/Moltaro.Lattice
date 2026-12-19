namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// A user of the scalar form with an Int64 version, the class of User in the schema of VersionedUsers.
internal sealed class Int64VersionedUser
{
    public long Id { get; set; }

    public string Login { get; set; } = "";

    public string Email { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public string Region { get; set; } = "";

    public bool IsActive { get; set; }

    public long Version { get; set; }
}
