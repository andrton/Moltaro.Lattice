using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Moltaro.Lattice.Measurements.Host;

namespace Moltaro.Lattice.Measurements.Scenarios.StorageChurn;

internal static class MeasurementEnvironment
{
    public static async Task<Snapshot> CaptureAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The development-5 measurement uses Windows counters.");
        }

        using var process = Process.GetCurrentProcess();
        var processor = (string?)Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null);
        var memory = WindowsMemoryStatus.Read();
        ChurnAudit.Require(WindowsKernel.GetSystemTimes(out var idle, out var kernel, out var user), "Windows did not report system activity.");
        await Task.Delay(TimeSpan.FromSeconds(1), token);
        ChurnAudit.Require(WindowsKernel.GetSystemTimes(out var afterIdle, out var afterKernel, out var afterUser), "Windows did not report system activity.");
        ulong total = afterKernel - kernel + afterUser - user;
        ChurnAudit.Require(total > 0, "The Windows idle sample had no elapsed CPU ticks.");
        return new Snapshot(processor?.Trim(), RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription,
            RuntimeInformation.ProcessArchitecture.ToString(), (long)process.ProcessorAffinity, Environment.ProcessorCount,
            memory.TotalPhysical, memory.AvailablePhysical, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            (double)(afterIdle - idle) / total);
    }

    internal sealed record Snapshot(string? Processor, string OperatingSystem, string Runtime, string Architecture,
        long Affinity, int LogicalProcessors, ulong PhysicalMemory, ulong AvailablePhysicalMemory,
        long GcAvailableMemory, double OneSecondMachineIdleFraction);
}
