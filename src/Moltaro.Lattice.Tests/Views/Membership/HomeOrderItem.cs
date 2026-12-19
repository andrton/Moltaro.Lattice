namespace Moltaro.Lattice.Tests.Views.Membership;

// The class of a schema in which the address stores DisplayOrder and the item does not.
internal sealed class HomeOrderItem : MembershipKey
{
    [LatticeNotStored]
    public int DisplayOrder { get; set; }

    public HomeOrderAddress Home { get; set; } = new();
}
