namespace Moltaro.Lattice.AspNet.Identity.Tests;

// The role class of LatticeSpecificationTests, which compares by id as SpecificationUser does.
public sealed class SpecificationRole : IdentityRole
{
    public SpecificationRole()
    {
    }

    public SpecificationRole(string roleName)
        : base(roleName)
    {
    }

    public override bool Equals(object? obj) => obj is SpecificationRole other && other.Id == Id;

    public override int GetHashCode() => Id.GetHashCode();
}
