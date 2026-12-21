namespace Moltaro.Lattice.AspNet.Identity.Tests;

// The user class of LatticeSpecificationTests. Some of the published tests compare a user with the
// one they read again, and a read returns a copy, so two users with one id are equal here.
public sealed class SpecificationUser : IdentityUser
{
    public override bool Equals(object? obj) => obj is SpecificationUser other && other.Id == Id;

    public override int GetHashCode() => Id.GetHashCode();
}
