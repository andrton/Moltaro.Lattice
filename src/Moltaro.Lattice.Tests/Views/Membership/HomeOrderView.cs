namespace Moltaro.Lattice.Tests.Views.Membership;

[LatticeView(typeof(HomeOrderItem))]
[LatticeViewField(nameof(HomeOrderItem.DisplayOrder), Ignore = true)]
[LatticeViewField("Home.DisplayOrder", Ignore = true)]
internal readonly ref partial struct HomeOrderView;
