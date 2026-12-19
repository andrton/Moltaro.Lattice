namespace Moltaro.Lattice.Tests.Views.Membership;

// The class of a schema in which neither the item nor its address stores DisplayOrder.
internal sealed class MembershipItem : MembershipKey
{
    [LatticeNotStored]
    public int DisplayOrder { get; set; }

    public MembershipAddress Home { get; set; } = new();
}
