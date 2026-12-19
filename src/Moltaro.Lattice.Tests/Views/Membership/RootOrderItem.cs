namespace Moltaro.Lattice.Tests.Views.Membership;

// The class of a schema in which the item stores DisplayOrder and its address does not.
internal sealed class RootOrderItem : MembershipKey
{
    public int DisplayOrder { get; set; }

    public RootOrderAddress Home { get; set; } = new();
}
