using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The scenario queued-burst: a burst of writes already queued on a child when it begins to follow, so that
// its sender, whose socket sends can complete inline, may drain the queue before the follower receives the
// first reply. The master of forwarding-costs and one child in the same process, at the default
// SlowPeerTimeout. The child is held where it begins to follow (EngineTestInputs.BeforeChildFollowing)
// until the burst of replaces of small blobs waits in the queue of its sender; then it goes on.
//
// After a round of warm-up that is not reported, for bursts of 1,000, 4,096 and 10,000 writes, three rounds
// each: from the release, the first and the last send that carries a WriteRequest frame
// (BeforeChildSendAdmission), and the first and the last reply decision (BeforeChildEvidenceDecision); the
// send order, as how many WriteRequest frames and bytes went before the first reply decision; the longest
// time from the queuing of the burst to a reply decision against the SlowPeerTimeout; and the outcome of
// every write, which says whether a reply the child had received missed its deadline.
internal static class QueuedBurstScenario
{
    public const string Name = "queued-burst";

    private const int Rounds = 3;

    private static readonly int[] Bursts = [1_000, 4_096, 10_000];

    public static IReadOnlyList<string> Run()
    {
        var lines = new List<string>
        {
            $"Master of forwarding-costs; one child in the same process, SlowPeerTimeout {new LatticeDatabaseOptions().SlowPeerTimeout.TotalSeconds} s; times from the release of the child's start to follow",
            "",
        };

        _ = Burst(Bursts[0]);

        foreach (var burst in Bursts)
        {
            for (var round = 1; round <= Rounds; round++)
            {
                lines.Add($"{ReadSeries.Number(burst)} writes queued, round {round}: {Burst(burst)}");
            }
        }

        return lines;
    }

    private static string Burst(int writes)
    {
        using var master = ForwardingCostsScenario.OpenMaster();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var sends = new List<(long At, int Length, int Requests)>();
        var decisions = new List<long>();
        using var child = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
        }, new EngineTestInputs
        {
            BeforeChildFollowing = () =>
            {
                reached.Set();
                release.Wait(DeliveryChecks.Bound);
            },
            BeforeChildSendAdmission = bytes =>
            {
                var requests = WriteRequests(bytes.Span);

                if (requests > 0)
                {
                    lock (sends)
                    {
                        sends.Add((Stopwatch.GetTimestamp(), bytes.Length, requests));
                    }
                }
            },
            BeforeChildEvidenceDecision = id =>
            {
                // Zero is the master's Closed, not a reply.
                if (id != 0)
                {
                    lock (decisions)
                    {
                        decisions.Add(Stopwatch.GetTimestamp());
                    }
                }
            },
        });

        child.OpenAsync().AsTask().GetAwaiter().GetResult();

        if (!reached.Wait(DeliveryChecks.Bound))
        {
            throw new TimeoutException("The child did not reach the start of its following.");
        }

        var blobs = child.Set("Blob");
        var small = Enumerable.Range(1, 1_000).Select(id => blobs.Get((long)id)!).ToArray();
        var queuedAt = Stopwatch.GetTimestamp();
        var calls = Enumerable.Range(0, writes).Select(index => blobs.ReplaceAsync(small[index % small.Length]).AsTask()).ToArray();
        var queued = child.GetLocalStatus().QueuedWrites;
        var released = Stopwatch.GetTimestamp();

        release.Set();
        _ = Task.WhenAll(calls).ContinueWith(_ => { }, TaskScheduler.Default).Wait(DeliveryChecks.Bound);

        var outcomes = calls
            .GroupBy(call => call.Status == TaskStatus.RanToCompletion ? "committed" : call.Exception?.InnerException is LatticeException failure ? failure.Error.ToString() : call.Status.ToString())
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key} {group.Count()}");

        lock (sends)
        {
            lock (decisions)
            {
                if (decisions.Count == 0 || sends.Count == 0)
                {
                    return $"{queued} queued at the release; {sends.Count} sends, {decisions.Count} reply decisions; outcomes {string.Join(", ", outcomes)}";
                }

                var first = decisions.Min();
                var before = sends.Where(send => send.At < first).ToList();

                return $"{queued} queued at the release; sends from {Since(released, sends[0].At)} to {Since(released, sends[^1].At)} ms, {sends.Count} in all; " +
                    $"reply decisions from {Since(released, first)} to {Since(released, decisions.Max())} ms, {decisions.Count} in all; " +
                    $"before the first reply decision {before.Sum(send => send.Requests)} WriteRequest frames in {before.Count} sends of {ReadSeries.Number(before.Sum(send => (long)send.Length))} bytes; " +
                    $"the last reply decision {Since(queuedAt, decisions.Max())} ms after the burst was queued; outcomes {string.Join(", ", outcomes)}; the child {child.GetLocalStatus().Connection}";
            }
        }
    }

    // The WriteRequest frames that begin in the bytes of a send; a send that continues a frame cut by a
    // short count begins with no header and counts none.
    private static int WriteRequests(ReadOnlySpan<byte> bytes)
    {
        var requests = 0;

        while (bytes.Length >= Protocol.HeaderSize && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == Protocol.Magic)
        {
            if ((FrameKindEnum)BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]) == FrameKindEnum.WriteRequest)
            {
                requests++;
            }

            var length = Protocol.HeaderSize + (long)BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
            bytes = length < bytes.Length ? bytes[(int)length..] : [];
        }

        return requests;
    }

    private static string Since(long from, long at) =>
        Stopwatch.GetElapsedTime(from, at).TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);
}
