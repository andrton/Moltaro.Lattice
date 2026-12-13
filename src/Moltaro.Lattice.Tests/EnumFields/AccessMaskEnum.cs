namespace Moltaro.Lattice.Tests.EnumFields;

[Flags]
internal enum AccessMaskEnum : ulong
{
    Read = 1,
    Write = 2,
    Both = Read | Write,
}
