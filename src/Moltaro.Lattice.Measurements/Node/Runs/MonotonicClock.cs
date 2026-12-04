using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// The clock of a timed run inside the Linux container: CLOCK_MONOTONIC in nanoseconds, a sleep to an
// absolute time of that clock with clock_nanosleep and TIMER_ABSTIME, and the processor time of the
// calling thread from CLOCK_THREAD_CPUTIME_ID. An absolute sleep wakes at the time it names however long
// the thread took to call it, so a stream that sleeps to each scheduled start does not drift, and it uses
// no processor while it sleeps. The run's times are read from this clock alone, so that a scheduled start
// and the moment a thread wakes for it are on one clock.
internal static class MonotonicClock
{
    private const int Monotonic = 1;

    private const int ThreadProcessorTime = 3;

    private const int AbsoluteTime = 1;

    // The error clock_nanosleep returns when a signal interrupted the sleep before its time.
    private const int Interrupted = 4;

    public static long Now() => Read(Monotonic);

    // The processor time the calling thread has used, in nanoseconds.
    public static long ThreadTime() => Read(ThreadProcessorTime);

    // Sleeps until the time of the clock given, in nanoseconds; returns at once when it has passed.
    public static void SleepUntil(long nanoseconds)
    {
        var due = new Timespec(nanoseconds / 1_000_000_000, nanoseconds % 1_000_000_000);
        int result;

        do
        {
            result = clock_nanosleep(Monotonic, AbsoluteTime, ref due, IntPtr.Zero);
        }
        while (result == Interrupted);

        if (result != 0)
        {
            throw new InvalidOperationException($"clock_nanosleep failed with error {result}.");
        }
    }

    private static long Read(int clock)
    {
        if (clock_gettime(clock, out var time) != 0)
        {
            throw new InvalidOperationException($"clock_gettime of clock {clock} failed with error {Marshal.GetLastPInvokeError()}.");
        }

        return time.Seconds * 1_000_000_000 + time.Nanoseconds;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int clock_gettime(int clock, out Timespec time);

    [DllImport("libc")]
    private static extern int clock_nanosleep(int clock, int flags, ref Timespec request, IntPtr remain);

    // struct timespec of 64-bit Linux.
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Timespec(long Seconds, long Nanoseconds);
}
