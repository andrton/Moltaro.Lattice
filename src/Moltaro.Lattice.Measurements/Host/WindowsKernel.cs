using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Measurements.Host;

// The two calls of kernel32 through which the program reads a Windows host: the free physical memory and
// the processor times of the whole machine. Kernel time includes idle time, so the busy time of an
// interval is kernel plus user minus idle.
internal static class WindowsKernel
{
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GlobalMemoryStatusEx(ref WindowsMemoryStatus status);
}
