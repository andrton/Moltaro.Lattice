namespace Moltaro.Lattice.Tests.Views.Membership;

[LatticeView(typeof(HomeOrderItem))]
[LatticeViewField("Home.DisplayOrder", Ignore = true)]
internal readonly ref partial struct HomeOrderView;
