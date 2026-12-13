namespace Moltaro.Lattice.Tests.EnumFields;

internal sealed class Permission
{
    public int Id { get; set; }

    public StageEnum Stage { get; set; }

    public AccessMaskEnum Mask { get; set; }
}
