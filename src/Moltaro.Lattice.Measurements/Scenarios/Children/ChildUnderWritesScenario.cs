using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Reads;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The scenario child-under-writes: what it takes a child to load the database of a master that keeps
// writing, and what the load costs the readers of the master.
//
// The master is the database of the read scenarios (UserDatabase): the 100,000 users of the scalar form of
// the reference fixture, MemoryOnly, accepting children on the loopback interface. One writer replaces
// the users in turn with the values they have; of every 50 changes it makes 48 single replaces and one
// write batch that replaces two users. It runs at one of two rates: the ordinary profile of 200 changes a
// second, paced against the clock (192 singles and 4 batches a second), and the full rate of one caller
// that awaits each write. Sixteen readers read by key through the class beside it, as in write-callers,
// every 64th read timed. Children are instances of the engine in the same process, opened at the address
// of the master.
//
// For each rate, after a warm-up of the writer:
// - no load: the readers beside the writer, for a window of a second, about as long as a load takes, the
//   line the others are read against;
// - 1, 5 and 10 children load at once, 10 being the default ConcurrentChildLoadLimit: for each child its
//   time from the open to Ready and what its catch-up reports — the start and the end position of its
//   load, the transactions between them, the time from LoadEnd to Ready, and of the states those
//   transactions carried how many the rule applied and how many it skipped — and the read p99 of the
//   master during the loads. Then the children follow the writer for two seconds: the transactions a
//   second of the master and of each child, how far each is behind at the end, and 16 readers by key on
//   the first child, its local reads. At the ordinary profile a burst of 10,000 changes a second follows
//   for two seconds, and two more seconds of the ordinary profile after it.
// Every window reports what the master held: the peaks of QueuedWrites, its admission, and of
// PendingDeliveryBytes, its backlog, both sampled every 5 ms, and the bytes of the arrays of its operation
// receipts at the end of the window. Children that lost their claim on delivery by the end of the loads
// are reported, and that load is not followed.
//
// Both sides run in one process, so the children's work takes processors from the master's readers. A
// run takes a few minutes on the development machine.
internal static class ChildUnderWritesScenario
{
    public const string Name = "child-under-writes";

    private const int Readers = 16;

    private const int TimedEvery = 64;

    private const int OrdinaryRate = 200;

    private const int BurstRate = 10_000;

    // Of every 50 changes, 48 single replaces and one batch of two.
    private const int SinglesPerBatch = 48;

    private static readonly int[] Loads = [1, 5, 10];

    private static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(0.5);

    private static readonly TimeSpan Following = TimeSpan.FromSeconds(2);

    // The window of the readers with no load, about as long as a load takes.
    private static readonly TimeSpan Baseline = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan Sampling = TimeSpan.FromMilliseconds(5);

    public static IReadOnlyList<string> Run()
    {
        using var users = UserDatabase.Load(listenUri: new Uri("lattice://127.0.0.1:0"));

        var keys = users.Keys(ReadByKeyScenario.KeySeed, ReadSeries.Reads);
        var lines = new List<string>
        {
            users.Fixture,
            $"{users.Loaded}; listening at {users.ListenUri}",
            $"Readers: {Readers} through the class, of keys drawn from 1 to {ReadSeries.Number(users.Count)} with seed {ReadByKeyScenario.KeySeed}, every {TimedEvery}th read timed; QueuedWrites and PendingDeliveryBytes sampled every {Sampling.TotalMilliseconds} ms",
            "",
        };

        foreach (var paced in new[] { true, false })
        {
            var rate = paced ? $"the ordinary profile of {OrdinaryRate} changes a second" : "the full rate of one caller";
            using var writer = new Writer(users, paced ? OrdinaryRate : 0);

            Thread.Sleep(WarmUp);

            // The line the loads are read against, before them.
            lines.Add($"Writer at {rate}, no load, a window of {Milliseconds(Baseline)} ms: {Readings(users, keys, Baseline)}");

            foreach (var children in Loads)
            {
                var load = Load(users, keys, writer, children, paced);

                lines.AddRange(load.Select(line => $"Writer at {rate}, {children} {(children == 1 ? "child loads" : "children load at once")}: {line}"));
            }

            lines.Add("");
        }

        return lines;
    }

    // The children load at once beside the readers; then they follow the writer for a while, and through a
    // burst when the writer is paced.
    private static List<string> Load(UserDatabase users, long[] keys, Writer writer, int children, bool paced)
    {
        var lines = new List<string>();
        var instances = Enumerable.Range(0, children).Select(_ => (EngineDatabase)LatticeDatabase.Create(ChildOptions(users.ListenUri!))).ToList();

        try
        {
            string read;
            string held;

            using (var readers = new ReaderGroup(users.ByClass, keys))
            using (var sampler = new Sampler(users.Database))
            {
                var started = Stopwatch.GetTimestamp();
                var times = instances.Select(child => Task.Run(() =>
                {
                    child.OpenAsync().AsTask().GetAwaiter().GetResult();

                    return Stopwatch.GetElapsedTime(started);
                })).ToArray();

                if (!Task.WaitAll(times, DeliveryChecks.Bound))
                {
                    throw new TimeoutException("The children did not finish loading beside the writer.");
                }

                read = readers.Stop();
                held = sampler.Stop();

                for (var index = 0; index < instances.Count; index++)
                {
                    lines.Add(CatchUp(index, instances[index], times[index].Result));
                }
            }

            lines.Add($"master during the load: {read}; {held}");

            // A child that lost its claim during the load is a result of the run, which then ends this load.
            var claims = DeliveryChecks.Claims(users.Database);
            if (claims < children)
            {
                lines.Add($"{children - claims} of {children} children lost their claim on delivery by the end of the loads, at a PendingDeliveryByteLimit of {ReadSeries.Number(users.Database.Parts!.Delivery.ByteLimit)} bytes; no following measured");
                return lines;
            }

            DeliveryChecks.RequireFollowing(users.Database, children);
            lines.Add(Follow(users, keys, instances, "following"));

            if (paced)
            {
                writer.Pace(BurstRate);
                lines.Add(Follow(users, keys, instances, $"a burst of {ReadSeries.Number(BurstRate)} changes a second"));
                writer.Pace(OrdinaryRate);
                lines.Add(Follow(users, keys, instances, "the ordinary profile after the burst"));
            }

            return lines;
        }
        finally
        {
            foreach (var child in instances)
            {
                child.Dispose();
            }

            DeliveryChecks.WaitForDrain(users.Database, children: 0);
        }
    }

    private static string CatchUp(int index, EngineDatabase child, TimeSpan ready)
    {
        var report = child.CatchUp!.Value;
        var carried = report.Applied + report.Skipped;
        var share = carried == 0 ? "none" : $"{(100.0 * report.Skipped / carried).ToString("F1", CultureInfo.InvariantCulture)} %";

        return $"child {index + 1} Ready in {Milliseconds(ready)} ms; S {report.CaptureStart}, R {report.Readiness}, {report.Roots} roots, {report.Readiness - report.CaptureStart} transactions in (S, R], LoadEnd to Ready {Milliseconds(report.Duration)} ms, states applied {report.Applied}, skipped {report.Skipped} ({share})";
    }

    // The children follow the writer for a while: the rates of both sides, the lag at the end, the local
    // reads of the first child and what the master held.
    private static string Follow(UserDatabase users, long[] keys, List<EngineDatabase> children, string window)
    {
        string local;
        string held;
        double elapsed;
        long masterBefore;
        long masterAfter;
        long[] childrenBefore;
        long[] childrenAfter;

        using (var readers = new ReaderGroup(children[0].Set<FixtureUser>(), keys))
        using (var sampler = new Sampler(users.Database))
        {
            masterBefore = users.Counters.PublishedSequence;
            childrenBefore = [.. children.Select(child => child.Counters.PublishedSequence)];
            var started = Stopwatch.GetTimestamp();

            Thread.Sleep(Following);

            elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
            masterAfter = users.Counters.PublishedSequence;
            childrenAfter = [.. children.Select(child => child.Counters.PublishedSequence)];
            local = readers.Stop();
            held = sampler.Stop();
        }

        var parts = new List<string> { $"{window} for {Following.TotalSeconds} s: master {PerSecond(masterAfter - masterBefore, elapsed)} transactions/s" };

        for (var index = 0; index < children.Count; index++)
        {
            parts.Add($"child {index + 1} applied {PerSecond(childrenAfter[index] - childrenBefore[index], elapsed)} transactions/s, {masterAfter - childrenAfter[index]} behind at the end");
        }

        parts.Add($"local reads of child 1: {local}");
        parts.Add(held);

        DeliveryChecks.RequireFollowing(users.Database, children.Count);
        return string.Join("; ", parts);
    }

    private static string Readings(UserDatabase users, long[] keys, TimeSpan window)
    {
        using var readers = new ReaderGroup(users.ByClass, keys);

        Thread.Sleep(window);

        return readers.Stop();
    }

    private static LatticeDatabaseOptions ChildOptions(Uri masterUri) => new()
    {
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = masterUri,
    };

    private static string PerSecond(long count, double seconds) => ReadSeries.Number((long)Math.Round(count / seconds));

    private static string Milliseconds(TimeSpan elapsed) => elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);

    // One writer on a thread of its own, from its making to its Dispose: it replaces the users in turn, 48
    // singles and then a batch of two, paced to the changes a second it was last given, or as fast as it
    // awaits its writes at zero. A new pace counts from the moment it is given.
    private sealed class Writer : IDisposable
    {
        private readonly Thread _thread;

        private volatile int _rate;

        private volatile bool _stopping;

        public Writer(UserDatabase users, int rate)
        {
            _rate = rate;
            _thread = new Thread(() =>
            {
                var paced = -1;
                var started = 0L;
                var changes = 0L;

                for (var unit = 0L; !_stopping; unit++)
                {
                    var perSecond = _rate;

                    if (perSecond != paced)
                    {
                        paced = perSecond;
                        started = Stopwatch.GetTimestamp();
                        changes = 0;
                    }

                    if (perSecond > 0)
                    {
                        var due = TimeSpan.FromSeconds((double)changes / perSecond);
                        var wait = due - Stopwatch.GetElapsedTime(started);

                        if (wait > TimeSpan.Zero)
                        {
                            Thread.Sleep(wait);
                        }
                    }

                    if (unit % (SinglesPerBatch + 1) == SinglesPerBatch)
                    {
                        users.ReplaceNextTwo();
                        changes += 2;
                    }
                    else
                    {
                        users.ReplaceNext();
                        changes++;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "Writer",
            };

            _thread.Start();
        }

        public void Pace(int rate) => _rate = rate;

        public void Dispose()
        {
            _stopping = true;
            _thread.Join();
        }
    }

    // Sixteen readers on threads of their own, from its making to Stop, every 64th read timed.
    private sealed class ReaderGroup : IDisposable
    {
        private const int MostTicks = 100_000;

        private readonly List<Thread> _threads = [];

        private readonly long[] _reads = new long[Readers];

        private readonly long[][] _times = new long[Readers][];

        private readonly long _started = Stopwatch.GetTimestamp();

        private volatile bool _stopping;

        private string? _result;

        public ReaderGroup(ILatticeSet<FixtureUser> users, long[] keys)
        {
            for (var reader = 0; reader < Readers; reader++)
            {
                var index = reader;

                _times[index] = new long[MostTicks + 1];
                _threads.Add(new Thread(() => Read(users, keys, index))
                {
                    IsBackground = true,
                    Name = $"Reader {index}",
                });
            }

            foreach (var thread in _threads)
            {
                thread.Start();
            }
        }

        // Stops the readers and returns their line: reads a second, p50 and p99 of a read.
        public string Stop()
        {
            if (_result is not null)
            {
                return _result;
            }

            _stopping = true;

            foreach (var thread in _threads)
            {
                thread.Join();
            }

            var elapsed = Stopwatch.GetElapsedTime(_started).TotalSeconds;
            var merged = new long[MostTicks + 1];

            foreach (var histogram in _times)
            {
                for (var ticks = 0; ticks < merged.Length; ticks++)
                {
                    merged[ticks] += histogram[ticks];
                }
            }

            _result = $"{PerSecond(_reads.Sum(), elapsed)} reads/s, read p50 {Microseconds(Percentile(merged, 0.50))}, p99 {Microseconds(Percentile(merged, 0.99))}";

            return _result;
        }

        public void Dispose() => Stop();

        private static long Percentile(long[] histogram, double fraction)
        {
            var rank = Math.Max(1, (long)Math.Ceiling(fraction * histogram.Sum()));
            var seen = 0L;

            for (var ticks = 0; ticks < histogram.Length; ticks++)
            {
                seen += histogram[ticks];

                if (seen >= rank)
                {
                    return ticks;
                }
            }

            return 0;
        }

        private static string Microseconds(long ticks) =>
            $"{(ticks * 1_000_000.0 / Stopwatch.Frequency).ToString("F2", CultureInfo.InvariantCulture)} µs";

        private void Read(ILatticeSet<FixtureUser> users, long[] keys, int reader)
        {
            var index = reader * (keys.Length / Readers);
            var times = _times[reader];
            var reads = 0L;

            while (!_stopping)
            {
                var timed = reads % TimedEvery == 0;
                var before = timed ? Stopwatch.GetTimestamp() : 0;

                if (users.Get(keys[index]) is null)
                {
                    throw new InvalidOperationException($"The user {keys[index]} was not found.");
                }

                if (timed)
                {
                    times[Math.Min(Stopwatch.GetTimestamp() - before, MostTicks)]++;
                }

                reads++;
                index = index + 1 == keys.Length ? 0 : index + 1;
            }

            _reads[reader] = reads;
        }
    }

    // Samples QueuedWrites and PendingDeliveryBytes of the master on a thread of its own, from its making
    // to Stop, which reads the bytes of its operation receipts.
    private sealed class Sampler : IDisposable
    {
        private readonly EngineDatabase _master;

        private readonly Thread _thread;

        private volatile bool _stopping;

        private int _queued;

        private long _pending;

        private string? _result;

        public Sampler(EngineDatabase master)
        {
            _master = master;
            _thread = new Thread(() =>
            {
                while (!_stopping)
                {
                    var counters = master.Counters;

                    _queued = Math.Max(_queued, counters.QueuedWrites);
                    _pending = Math.Max(_pending, counters.PendingDeliveryBytes);
                    Thread.Sleep(Sampling);
                }
            })
            {
                IsBackground = true,
                Name = "Sampler",
            };

            _thread.Start();
        }

        public string Stop()
        {
            if (_result is null)
            {
                _stopping = true;
                _thread.Join();
                _result = $"peak QueuedWrites {_queued}, peak PendingDeliveryBytes {ReadSeries.Number(_pending)}, operation receipts {ReadSeries.Number(HeldBytes.Of(_master, "OperationReceipts"))} bytes at the end";
            }

            return _result;
        }

        public void Dispose() => Stop();
    }
}
