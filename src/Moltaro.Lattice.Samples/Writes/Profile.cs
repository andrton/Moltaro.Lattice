namespace Moltaro.Lattice.Samples.Writes;

// A profile people edit in a form, bound to the entity type Profile of VersionSample, whose version is
// the String field ConcurrencyStamp.
internal sealed class Profile
{
    public string Login { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public string? ConcurrencyStamp { get; set; }
}
