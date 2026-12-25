using System.Diagnostics;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Engine.Delivery;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// A disappearing child releases its history too, or leaves a claim on it for its return. Read
// the number of followers and the pending bytes in one hold so an eviction cannot pass for an Applied.
// Between rounds wait for every old connection to leave before opening the next.
internal static class DeliveryChecks
{
    public static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);

    // Used while writes continue and some lag is expected.
    public static void RequireFollowing(EngineDatabase master, int children)
    {
        var tail = master.Parts!.Delivery;
        lock (tail.Writes)
        {
            RequireFollowing(tail, children);
        }
    }

    // The children connected now, loading or following.
    public static int Connected(EngineDatabase master)
    {
        var tail = master.Parts!.Delivery;
        lock (tail.Writes)
        {
            return Connected(tail);
        }
    }

    public static void WaitForDrain(EngineDatabase master, int children, bool spin = false) =>
        Drain(master, children, spin, failOnLoss: true);

    // For a run that records a lost claim instead of failing: false as soon as fewer children follow.
    public static bool WaitForDrainOrLoss(EngineDatabase master, int children) =>
        Drain(master, children, spin: false, failOnLoss: false);

    private static bool Drain(EngineDatabase master, int children, bool spin, bool failOnLoss)
    {
        var tail = master.Parts!.Delivery;
        var started = Stopwatch.GetTimestamp();

        while (true)
        {
            lock (tail.Writes)
            {
                if (children > 0)
                {
                    if (!failOnLoss && Connected(tail) < children)
                    {
                        return false;
                    }

                    RequireFollowing(tail, children);
                }

                if (tail.CursorCount == children && tail.PendingBytes == 0)
                {
                    return true;
                }

                if (Stopwatch.GetElapsedTime(started) >= Bound)
                {
                    throw new TimeoutException($"Expected {children} children with no pending writes within {Bound}. Found {tail.CursorCount} with {tail.PendingBytes} bytes pending.");
                }
            }

            // Preserve the polling interval of the latency measurement.
            if (spin)
            {
                Thread.SpinWait(20);
            }
            else
            {
                Thread.Sleep(1);
            }
        }
    }

    // Under the lock of the writes: the cursors that are not the claims of lost children.
    public static int Connected(DeliveryTail tail) => tail.CursorCount - tail.ClaimCount;

    private static void RequireFollowing(DeliveryTail tail, int children)
    {
        if (tail.CursorCount != children || tail.ClaimCount != 0 || tail.ActiveCaptures != 0)
        {
            throw new InvalidOperationException($"Expected {children} following children. Found {tail.CursorCount} subscribers, including {tail.ActiveCaptures} still loading and {tail.ClaimCount} that lost their connection.");
        }
    }
}
