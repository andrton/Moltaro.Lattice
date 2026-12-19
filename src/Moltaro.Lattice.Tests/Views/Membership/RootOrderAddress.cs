namespace Moltaro.Lattice.Tests.Views.Membership;

internal sealed class RootOrderAddress
{
    public int Zip { get; set; }

    [LatticeNotStored]
    public int DisplayOrder { get; set; }
}
