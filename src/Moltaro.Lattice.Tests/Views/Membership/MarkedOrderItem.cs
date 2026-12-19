namespace Moltaro.Lattice.Tests.Views.Membership;

// The class of a schema in which neither the item nor its address stores DisplayOrder; the item
// inherits the property and its mark.
internal sealed class MarkedOrderItem : MarkedOrderBase
{
    public MembershipAddress Home { get; set; } = new();
}
