using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Reads;
using Moltaro.Lattice.Measurements.Scenarios.Remote;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Measurements.Scenarios.Writes;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The scenario following-children: what children that follow a master cost its writers and its readers:
// writes a second and the time of a write of 1 and of 16 callers with no child, one and two children
// following, and reads by key on 16 threads beside 16 callers. The series are those of write-callers
// (WriteCallersScenario.Series), on the same database, accepting children on the loopback interface; a
// master with no child encodes and retains nothing, which write-callers measures against a build of the
// engine that had no replication.
//
// The rounds alternate, no child, one, two, one and two in processes of their own, and again, so that each
// is measured twice and a drift of the machine shows; a series of one caller with no child runs first and
// is not reported, so that the laptop of development has left the short burst of speed it starts a load
// with (its single caller ran 2.5 to 3 times faster in the first seconds of a run than afterwards on
// 17 November 2026). For each round, the children are opened at the address of the master and follow it
// through every series. After each series the time until all those children have acknowledged every
// write is reported, and the peak of PendingDeliveryBytes during it,
// sampled every 5 ms. Children in the process of the master take its processors as well, an upper bound
// of what a child costs it; children in processes of their own (RemoteChild) take processors of the same
// machine, but no thread, lock or heap of the master's process, and report after each series what they
// applied, allocated and spent of processor time, apart from the master's process.
//
// following-children-default runs the same rounds at the default PendingDeliveryByteLimit, under which
// a burst can make a child lose its claim on delivery. There a lost claim is a recorded line that ends its
// round, not a failure: when it was seen, the sampled peak of the pending history before it, the last
// sample before it and what the lost child had applied. The age of the oldest pending write at the removal
// has no reading outside the tail; a diagnostic build of the engine takes it.
//
// A run takes about five minutes on the development machine.
internal static class FollowingChildrenScenario
{
    public const string Name = "following-children";

    public const string DefaultLimitName = "following-children-default";

    private const int Readers = 16;

    // At the measured 179 bytes per transaction, 2.5 seconds at 635,376
    // writes per second would retain about 271 MiB without acknowledgements.
    // Allow 512 MiB for one such burst. This sizes the workload and makes
    // no guarantee that a child can keep up under the default limit.
    private const long PendingDeliveryByteLimit = 512L * 1024 * 1024;

    // The rounds: how many children, and whether they run in processes of their own (RemoteChild).
    private static readonly (int Children, bool Remote)[] Rounds =
    [
        (0, false), (1, false), (2, false), (1, true), (2, true),
        (0, false), (1, false), (2, false), (1, true), (2, true),
    ];

    // The series of a round: what its line says, its readers and its callers.
    private static readonly (string Label, int Readers, int Callers)[] Series =
    [
        ("1 caller that replace", 0, 1),
        ("16 callers that replace", 0, 16),
        ($"{Readers} readers beside 16 callers that replace", Readers, 16),
    ];

    private static readonly TimeSpan Sampling = TimeSpan.FromMilliseconds(5);

    public static IReadOnlyList<string> Run(bool defaultLimit)
    {
        using var users = UserDatabase.Load(listenUri: new Uri("lattice://127.0.0.1:0"),
            pendingDeliveryByteLimit: defaultLimit ? null : PendingDeliveryByteLimit);

        var keys = users.Keys(ReadByKeyScenario.KeySeed, ReadSeries.Reads);
        var lines = new List<string>
        {
            users.Fixture,
            $"{users.Loaded}; listening at {users.ListenUri}; PendingDeliveryByteLimit {ReadSeries.Number(users.Database.Parts!.Delivery.ByteLimit)} bytes{(defaultLimit ? ", the default; a lost claim ends its round" : "")}",
            "Series as in write-callers: callers that each await every write before the next, replacing users of their own; 16 readers through the class",
            "",
        };

        // Not reported (see the class).
        _ = WriteCallersScenario.Series(users, users, keys, readers: 0, 1, (caller, all) => WriteCallersScenario.Replacer(users, caller, all));

        foreach (var (children, remote) in Rounds)
        {
            DeliveryChecks.WaitForDrain(users.Database, children: 0);
            var instances = Enumerable.Range(0, children).Select(_ => remote ? (IDisposable)RemoteChild.Start(users.ListenUri!) : OpenChild(users.ListenUri!)).ToList();
            var of = $"{Of(children)}{(remote && children > 0 ? " in processes of their own" : "")}";

            try
            {
                foreach (var (label, readers, callers) in Series)
                {
                    var (line, lost) = Measured(users, instances, defaultLimit, () => WriteCallersScenario.Series(users, users, keys, readers, callers, (caller, all) => WriteCallersScenario.Replacer(users, caller, all)));

                    lines.Add($"{of}, {label}: {line}");

                    if (lost)
                    {
                        break;
                    }
                }
            }
            finally
            {
                foreach (var child in instances)
                {
                    child.Dispose();
                }
            }

            lines.Add("");
        }

        return lines;
    }

    // One series, with the peak of what the master held for its children during it and the time it took
    // afterwards until it held nothing for them: every child had applied every write of the series; or,
    // when a loss is recorded, the line of the loss and true.
    private static (string Line, bool Lost) Measured(UserDatabase users, List<IDisposable> instances, bool recordLoss, Func<string> series)
    {
        var children = instances.Count;
        var before = instances.OfType<RemoteChild>().Select(child => child.Report()).ToArray();
        var samples = new TailSamples(users);
        string line;
        var drained = true;
        var waited = new Stopwatch();

        try
        {
            line = series();
            waited.Start();

            if (children > 0 && recordLoss)
            {
                drained = DeliveryChecks.WaitForDrainOrLoss(users.Database, children);
            }
            else if (children > 0)
            {
                DeliveryChecks.WaitForDrain(users.Database, children);
            }

            waited.Stop();
        }
        finally
        {
            samples.Stop();
        }

        var remote = string.Concat(instances.OfType<RemoteChild>().Select((child, index) => Spent(index, before[index], child.Report())));

        if (!drained)
        {
            return ($"{line}; {samples.Loss(children, LostApplied(instances))}{remote}", true);
        }

        if (children == 0)
        {
            return ($"{line}; PendingDeliveryBytes peak {ReadSeries.Number(samples.Peak)}", false);
        }

        return ($"{line}; PendingDeliveryBytes peak {ReadSeries.Number(samples.Peak)}; the children had applied everything {Milliseconds(waited.Elapsed)} ms after the series{remote}", false);
    }

    // The lowest sequence a child that is no longer connected has applied; null when none is seen yet.
    private static long? LostApplied(List<IDisposable> instances)
    {
        var lost = new List<long>();

        foreach (var instance in instances)
        {
            if (instance is EngineDatabase child && child.GetLocalStatus().Connection != LatticeConnectionStateEnum.Connected)
            {
                lost.Add(child.Counters.PublishedSequence);
            }
            else if (instance is RemoteChild remote && remote.Report() is { Connected: false } report)
            {
                lost.Add(report.Applied);
            }
        }

        return lost.Count == 0 ? null : lost.Min();
    }

    private static string Spent(int index, RemoteChildReport before, RemoteChildReport after) =>
        $"; child {index + 1} in its process applied through {after.Applied}, allocated {ReadSeries.Number(after.Allocated - before.Allocated)} bytes and used {Milliseconds(after.Processor - before.Processor)} ms of processor time";

    private static EngineDatabase OpenChild(Uri masterUri)
    {
        var child = (EngineDatabase)LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = masterUri,
        });

        child.OpenAsync().AsTask().GetAwaiter().GetResult();

        return child;
    }

    private static string Of(int children) => children switch
    {
        0 => "No child",
        1 => "1 child following",
        _ => $"{children} children following",
    };

    private static string Milliseconds(TimeSpan elapsed) => elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);

    // The tail of the master sampled every 5 ms on a thread of its own, from its making to Stop, which takes
    // one more sample: the cursors and the pending bytes in one hold, and the sequence published then.
    private sealed class TailSamples
    {
        private readonly List<(long At, int Cursors, long Pending, long Published)> _samples = [];

        private readonly UserDatabase _users;

        private readonly Thread _thread;

        private volatile bool _stopping;

        public TailSamples(UserDatabase users)
        {
            _users = users;
            _thread = new Thread(() =>
            {
                while (!_stopping)
                {
                    Take();
                    Thread.Sleep(Sampling);
                }
            })
            {
                IsBackground = true,
                Name = "Sampler",
            };

            _thread.Start();
        }

        public long Peak => _samples.Max(sample => sample.Pending);

        public void Stop()
        {
            _stopping = true;
            if (!_thread.Join(DeliveryChecks.Bound))
            {
                throw new TimeoutException("The pending delivery sampler did not stop.");
            }

            Take();
        }

        // The line of a loss: the first sample with fewer cursors than children, and the samples before it.
        public string Loss(int children, long? applied)
        {
            var lost = _samples.FindIndex(sample => sample.Cursors < children);
            if (lost < 1)
            {
                return "a child had lost its claim on delivery before the first sample; the round ends here";
            }

            var last = _samples[lost - 1];
            var peak = _samples.Take(lost).Max(sample => sample.Pending);
            var through = applied is { } sequence ? sequence.ToString(CultureInfo.InvariantCulture) : "a position not read yet";

            return $"a child lost its claim on delivery {Milliseconds(Stopwatch.GetElapsedTime(_samples[0].At, _samples[lost].At))} ms into the series, and the round ends here; " +
                $"the pending history peaked at {ReadSeries.Number(peak)} bytes before it and held {ReadSeries.Number(last.Pending)} at the last sample before it, " +
                $"when the master had published through {last.Published}; the lost child had applied through {through} when asked after the series";
        }

        private void Take()
        {
            var tail = _users.Database.Parts!.Delivery;
            int cursors;
            long pending;

            lock (tail.Writes)
            {
                cursors = DeliveryChecks.Connected(tail);
                pending = tail.PendingBytes;
            }

            _samples.Add((Stopwatch.GetTimestamp(), cursors, pending, (long)Positions.SequenceOf(_users.Position)));
        }
    }
}
