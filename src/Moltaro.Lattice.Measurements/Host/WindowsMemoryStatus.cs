using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Measurements.Host;

// MEMORYSTATUSEX of Windows, filled by GlobalMemoryStatusEx. Length has to be set to the size of the
// structure before the call.
[StructLayout(LayoutKind.Sequential)]
internal struct WindowsMemoryStatus
{
    public uint Length;
    public uint Load;
    public ulong TotalPhysical;
    public ulong AvailablePhysical;
    public ulong TotalPageFile;
    public ulong AvailablePageFile;
    public ulong TotalVirtual;
    public ulong AvailableVirtual;
    public ulong AvailableExtendedVirtual;

    public static WindowsMemoryStatus Read()
    {
        var status = new WindowsMemoryStatus { Length = (uint)Marshal.SizeOf<WindowsMemoryStatus>() };

        return WindowsKernel.GlobalMemoryStatusEx(ref status) ? status : throw new InvalidOperationException("Windows did not report its memory.");
    }
}
