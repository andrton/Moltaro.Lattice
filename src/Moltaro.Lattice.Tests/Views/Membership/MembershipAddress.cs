namespace Moltaro.Lattice.Tests.Views.Membership;

internal sealed class MembershipAddress
{
    public int Zip { get; set; }

    [LatticeNotStored]
    public int DisplayOrder { get; set; }
}
