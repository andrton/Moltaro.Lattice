namespace Moltaro.Lattice.Tests.Views.Membership;

[LatticeView(typeof(RootOrderItem))]
[LatticeViewField(nameof(RootOrderItem.DisplayOrder), Ignore = true)]
internal readonly ref partial struct RootOrderView;
