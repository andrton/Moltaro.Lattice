using System.Diagnostics;
using Moltaro.Lattice.Engine;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// What a master does with its only child from now on, as each Look finds it: the loads the child began, what ended each of
// those that were lost, and the most the master held meanwhile. A child without a claim begins with a load, so each new
// connection is one.
internal sealed class DeliveryWatch
{
    private readonly EngineDatabase _master;

    private long _connectedAt;

    // The most that was pending since the child connected.
    private long _pending;

    public DeliveryWatch(EngineDatabase master)
    {
        _master = master;
        master.Budget.ResetPeak();
    }

    public bool IsConnected { get; private set; }

    public int LoadsBegun { get; private set; }

    public int LostToTheByteLimit { get; private set; }

    public int LostToTheTimeout { get; private set; }

    public int LostOtherwise { get; private set; }

    public int Lost => LostToTheByteLimit + LostToTheTimeout + LostOtherwise;

    public long PeakPending { get; private set; }

    // The memory of the master for what is pending, which its budget does not count.
    public long PeakBuffers { get; private set; }

    public long PeakCharged => _master.Budget.Peak;

    // Often enough that little is published between two of them.
    public void Look()
    {
        var tail = _master.Parts!.Delivery;
        bool isConnected;
        long pending;

        lock (tail.Writes)
        {
            isConnected = DeliveryChecks.Connected(tail) > 0;
            pending = tail.PendingBytes;
        }

        PeakPending = Math.Max(PeakPending, pending);
        PeakBuffers = Math.Max(PeakBuffers, tail.CapacityBytes);

        if (isConnected && !IsConnected)
        {
            LoadsBegun++;
            _connectedAt = Stopwatch.GetTimestamp();
            _pending = 0;
        }
        else if (!isConnected && IsConnected)
        {
            CountLoss(tail.ByteLimit, tail.PeerTimeout);
        }

        _pending = Math.Max(_pending, pending);
        IsConnected = isConnected;
    }

    // The master does not say which of its two limits ended the claim. What was pending at the last look is below the limit by
    // what was published since.
    private void CountLoss(long byteLimit, TimeSpan timeout)
    {
        if (_pending >= byteLimit / 4 * 3)
        {
            LostToTheByteLimit++;
        }
        else if (Stopwatch.GetElapsedTime(_connectedAt) >= timeout)
        {
            LostToTheTimeout++;
        }
        else
        {
            LostOtherwise++;
        }
    }
}
