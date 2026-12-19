namespace Moltaro.Lattice.Tests.Views.Membership;

// Marks DisplayOrder for the class derived from it, whose schema has no field for it.
internal class MarkedOrderBase : MembershipKey
{
    [LatticeNotStored]
    public int DisplayOrder { get; set; }
}
