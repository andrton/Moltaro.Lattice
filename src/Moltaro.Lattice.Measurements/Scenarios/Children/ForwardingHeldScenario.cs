using System.Diagnostics;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Remote;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Measurements.Scenarios.Writes;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The scenario forwarding-held: whether a master whose storage stops committing, saturated by forwarding
// children, still answers what does not wait for its storage. The master of forwarding-costs, its
// persistence step a HeldPersistence; four children in processes of their own (SaturatingForwarder), each
// with 64 callers that replace, one that looks up an outcome and one that cancels its replaces. After a
// warm-up of a second, three phases: the storage commits at once for 3 s, holds the commit in flight for
// 5 s, within the 10 s of the children's SlowPeerTimeout, and commits at once again for 3 s.
//
// For each phase, of the master: the transactions it published, the request frames it decoded
// (EngineTestInputs.ObserveMasterRequestFrame), write and status requests together, since the engine tells
// them apart only inside its receiver, and the peaks of its admitted writes (QueuedWrites) and of
// PendingDeliveryBytes, sampled every 100 ms. What a decoded request charges while it waits for admission
// has no counter of its own. Of each child: what its callers met (SaturatingForwarder.Phase), its status
// lookups apart from its writes, and the transactions it applied.
internal static class ForwardingHeldScenario
{
    public const string Name = "forwarding-held";

    private const int Forwarders = 4;

    private static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(1);

    private static readonly (string Name, TimeSpan Length, bool Held)[] Phases =
    [
        ("storage committing", TimeSpan.FromSeconds(3), false),
        ("storage held", TimeSpan.FromSeconds(5), true),
        ("storage committing again", TimeSpan.FromSeconds(3), false),
    ];

    private static readonly TimeSpan Sampling = TimeSpan.FromMilliseconds(100);

    public static IReadOnlyList<string> Run()
    {
        var storage = new HeldPersistence(holding: false, record: false);
        var frames = new long[1];
        using var master = ForwardingCostsScenario.OpenMaster(new EngineTestInputs
        {
            Persistence = storage,
            ObserveMasterRequestFrame = _ => Interlocked.Increment(ref frames[0]),
        });
        var forwarders = new List<SaturatingForwarder>();
        var lines = new List<string>
        {
            $"Master of forwarding-costs, listening at {master.ListenUri}; {Forwarders} children in processes of their own, each with {SaturatingForwarder.Callers} replacing callers, one looking up and one cancelling; their SlowPeerTimeout {SaturatingForwarder.SlowPeerTimeout.TotalSeconds} s",
            "",
        };

        try
        {
            for (var index = 0; index < Forwarders; index++)
            {
                forwarders.Add(SaturatingForwarder.Start(master.ListenUri!, index));
            }

            Thread.Sleep(WarmUp);

            foreach (var forwarder in forwarders)
            {
                _ = forwarder.EndPhase();
            }

            foreach (var (name, length, held) in Phases)
            {
                if (held)
                {
                    storage.Hold();
                }
                else
                {
                    storage.ReleaseAll();
                }

                var published = master.Counters.PublishedSequence;
                var decoded = Interlocked.Read(ref frames[0]);
                var peaks = Sample(master, length);

                lines.Add($"{name} for {length.TotalSeconds} s, master: {master.Counters.PublishedSequence - published} transactions published, {ReadSeries.Number(Interlocked.Read(ref frames[0]) - decoded)} request frames decoded, of writes and status lookups together; {peaks}");

                for (var index = 0; index < forwarders.Count; index++)
                {
                    lines.Add($"{name}, child {index + 1}: {forwarders[index].EndPhase()}");
                }
            }
        }
        finally
        {
            storage.ReleaseAll();

            foreach (var forwarder in forwarders)
            {
                forwarder.Dispose();
            }
        }

        return lines;
    }

    // The peaks of the master over the window given, sampled on this thread.
    private static string Sample(EngineDatabase master, TimeSpan window)
    {
        var queued = 0;
        var pending = 0L;
        var started = Stopwatch.GetTimestamp();

        while (Stopwatch.GetElapsedTime(started) < window)
        {
            var status = master.GetLocalStatus();

            queued = Math.Max(queued, status.QueuedWrites ?? 0);
            pending = Math.Max(pending, status.PendingDeliveryBytes ?? 0);
            Thread.Sleep(Sampling);
        }

        return $"peak QueuedWrites {queued}, peak PendingDeliveryBytes {ReadSeries.Number(pending)}";
    }
}
