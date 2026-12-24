using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Moltaro.Lattice.PostgreSql.Tests.Processes;

// Stops every thread of a process and lets them go on, as a paused machine does: its connections stay open and the
// system keeps taking bytes for them. Linux has signals for it, whose numbers are those of x64 and ARM64. Windows has no
// documented call for a whole process; the two of ntdll are the ones its own debugging tools use.
internal static class ProcessPause
{
    public const string Missing = "This system has no known call that stops a whole process.";

    private const int Continue = 18;
    private const int Stop = 19;

    public static bool Exists => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

    public static void Begin(Process process) =>
        Expect(OperatingSystem.IsWindows() ? NtSuspendProcess(process.SafeHandle) : kill(process.Id, Stop));

    public static void End(Process process) =>
        Expect(OperatingSystem.IsWindows() ? NtResumeProcess(process.SafeHandle) : kill(process.Id, Continue));

    private static void Expect(int result)
    {
        if (result != 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"The system did not change the process: 0x{result:X8}.");
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int process, int signal);

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtSuspendProcess(SafeHandle process);

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtResumeProcess(SafeHandle process);
}
