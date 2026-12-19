namespace Moltaro.Lattice.Tests.Views.Membership;

[LatticeView(typeof(RootOrderItem))]
[LatticeViewField(nameof(RootOrderItem.DisplayOrder), Ignore = true)]
[LatticeViewField("Home.DisplayOrder", Ignore = true)]
internal readonly ref partial struct RootOrderView;
