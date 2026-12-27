using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Reads;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The scenario child-reload: how long a child that has to load the database again is without it, and where that time goes.
// LatticeDatabaseOptions.ReloadReadTimeout is chosen by it: reads wait from the moment the child stops serving its old data
// until it is Ready again.
//
// The master is the database of the read scenarios (UserDatabase) with the number of users given on the command line,
// MemoryOnly, accepting children on the loopback interface. The children are in the same process, with the default options
// but for the pauses between their attempts, 1 ms, so that every load begins at once, as the first one of a child does with
// the defaults, and for ReloadReadTimeout, which is so long that no read is refused.
//
// The master keeps next to nothing for a child that is behind (PendingDeliveryByteLimit), so two changes published one right
// after the other make a load necessary: when the second comes, no child has confirmed the first, and the master gives all of
// them up. That is the loss, and the time counts from just before the two. A child that was fast enough and did not load is
// made to lose again, and its first try is not counted. The changes replace a user with the values it has, so every load
// brings the same data.
//
// It reports:
// - first opens of a child, the line the loads are read against;
// - 20 loads of one child, with the parts of their time, and what the child holds before the first, after one and after all;
//   the first load of a child is not one of them, as the first open is not: it took two to three times as long;
// - the same loads with 64 threads that read by key without a pause and wait during a load, and their longest read, beside
//   the longest one while nothing is loaded: with more threads than processors a read also waits for its processor;
// - the same loads with one thread that is nearly always inside a callback of TryView, for which a load has to wait;
// - ten children that load at the same time from the one master, until the first and until the last of them is Ready.
// The means of the parts add up to the mean of the whole; the medians need not.
//
// Both sides run in one process on the loopback interface, so a time holds no delay of a network, and the master and the
// child share the processors.
internal static class ChildReloadScenario
{
    public const string Name = "child-reload";

    private const int Loads = 20;

    private const int Readers = 64;

    private const int ChildrenAtOnce = 10;

    private const int RoundsAtOnce = 5;

    private static readonly TimeSpan CallbackTime = TimeSpan.FromMilliseconds(10);

    // Between two loads: the reads that waited have ended, and the child is at rest.
    private static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(5);

    public static IReadOnlyList<string> Run(int count)
    {
        using var users = UserDatabase.Load(listenUri: new Uri("lattice://127.0.0.1:0"), pendingDeliveryByteLimit: 1, count: count);
        var master = users.Counters.Arena;
        var lines = new List<string>
        {
            users.Fixture,
            $"{users.Loaded}; listening at {users.ListenUri}",
            $"Master: {ReadSeries.Number(users.Count)} users, {ReadSeries.Number(master.LiveBytes)} bytes live in the arena",
            "",
            $"First open of a child, {Loads} opens: {Distribution(FirstOpens(users))}",
            "",
        };

        lines.AddRange(OneChild(users));
        lines.Add("");
        lines.AddRange(OneChildWithReaders(users));
        lines.Add("");
        lines.AddRange(OneChildWithACallback(users));
        lines.Add("");
        lines.AddRange(ChildrenTogether(users));
        return lines;
    }

    // One open before them is not counted: it compiles the code.
    private static List<TimeSpan> FirstOpens(UserDatabase users)
    {
        var times = new List<TimeSpan>();

        for (var open = 0; open <= Loads; open++)
        {
            using var child = new ReloadingChild(users.ListenUri!);

            if (open > 0)
            {
                times.Add(child.FirstOpen);
            }
        }

        return times;
    }

    private static List<string> OneChild(UserDatabase users)
    {
        using var child = new ReloadingChild(users.ListenUri!);
        var before = HeldBy(child);
        _ = LoadAgain(users, child);
        var afterOne = HeldBy(child);
        var loads = new List<Load>();

        while (loads.Count < Loads)
        {
            Thread.Sleep(Rest);
            loads.Add(LoadAgain(users, child));
        }

        var afterAll = HeldBy(child);

        return
        [
            .. Describe("One child", loads),
            Compare("bytes the budget of the child counts", before.Budget, afterOne.Budget, afterAll.Budget),
            Compare("bytes live in its arena", before.Live, afterOne.Live, afterAll.Live),
            Compare("bytes of the segments of its arena", before.Segments, afterOne.Segments, afterAll.Segments),
        ];
    }

    private static List<string> OneChildWithReaders(UserDatabase users)
    {
        using var child = new ReloadingChild(users.ListenUri!);
        using var readers = new WaitingReaders(child.Database, users.Keys(ReadByKeyScenario.KeySeed, ReadSeries.Reads), Readers);
        var loads = new List<Load>();
        var longest = new List<TimeSpan>();
        var longestWithoutALoad = new List<TimeSpan>();
        _ = LoadAgain(users, child);
        Thread.Sleep(Rest);

        while (loads.Count < Loads)
        {
            _ = readers.TakeLongest();
            Thread.Sleep(Rest);
            longestWithoutALoad.Add(readers.TakeLongest());
            loads.Add(LoadAgain(users, child));
            Thread.Sleep(Rest);
            longest.Add(readers.TakeLongest());
        }

        return
        [
            .. Describe($"One child with {Readers} threads that read by key", loads),
            $"  the longest read of each load: {Distribution(longest)}",
            $"  the longest read of {Rest.TotalMilliseconds} ms before each load: {Distribution(longestWithoutALoad)}",
        ];
    }

    private static List<string> OneChildWithACallback(UserDatabase users)
    {
        using var child = new ReloadingChild(users.ListenUri!);
        var isStopping = false;
        var viewer = new Thread(() =>
        {
            var entities = child.Database.Set("User");

            while (!Volatile.Read(ref isStopping))
            {
                _ = entities.TryView(1L, static view =>
                {
                    Thread.Sleep(CallbackTime);
                    return true;
                }, out _);
            }
        })
        {
            IsBackground = true,
            Name = "Viewer",
        };
        viewer.Start();
        _ = LoadAgain(users, child);
        var loads = new List<Load>();

        while (loads.Count < Loads)
        {
            Thread.Sleep(Rest);
            loads.Add(LoadAgain(users, child));
        }

        Volatile.Write(ref isStopping, true);
        viewer.Join();
        return Describe($"One child with one thread inside a TryView callback of {CallbackTime.TotalMilliseconds} ms, one after the other", loads);
    }

    private static List<string> ChildrenTogether(UserDatabase users)
    {
        var children = new List<ReloadingChild>();

        try
        {
            while (children.Count < ChildrenAtOnce)
            {
                children.Add(new ReloadingChild(users.ListenUri!));
            }

            _ = LoadAgain(users, children);
            var first = new List<TimeSpan>();
            var last = new List<TimeSpan>();

            while (first.Count < RoundsAtOnce)
            {
                Thread.Sleep(Rest);
                var loads = LoadAgain(users, children);
                first.Add(loads.Min(load => load.Whole));
                last.Add(loads.Max(load => load.Whole));
            }

            return
            [
                $"{ChildrenAtOnce} children that load at the same time, {RoundsAtOnce} rounds, from the loss",
                $"  until the first of them is Ready and current again: {Distribution(first)}",
                $"  until the last of them is Ready and current again: {Distribution(last)}",
            ];
        }
        finally
        {
            children.ForEach(child => child.Dispose());
        }
    }

    private static Load LoadAgain(UserDatabase users, ReloadingChild child) => LoadAgain(users, [child])[0];

    // Makes every child load the database again and waits until all of them are back.
    private static List<Load> LoadAgain(UserDatabase users, IReadOnlyList<ReloadingChild> children)
    {
        var begun = Stopwatch.GetTimestamp();

        while (true)
        {
            var loads = children.Select(child => child.Loads).ToList();
            var ready = new long[children.Count];
            var lost = Stopwatch.GetTimestamp();
            users.ReplaceNext();
            users.ReplaceNext();
            var published = users.Position.Sequence;

            while (ready.Contains(0))
            {
                for (var index = 0; index < ready.Length; index++)
                {
                    if (ready[index] == 0 && children[index].IsCurrent(published))
                    {
                        ready[index] = Stopwatch.GetTimestamp();
                    }
                }

                if (Stopwatch.GetElapsedTime(begun) > Bound)
                {
                    throw new TimeoutException($"The children did not all load again within {Bound}: {string.Join("; ", children.Select(child => child.Database.GetLocalStatus()))}.");
                }

                Thread.SpinWait(20);
            }

            if (children.Select((child, index) => child.Loads == loads[index] + 1).All(hasLoaded => hasLoaded))
            {
                return children.Select((child, index) => child.LastLoad(lost, ready[index])).ToList();
            }
        }
    }

    private static List<string> Describe(string what, List<Load> loads) =>
    [
        $"{what}, {loads.Count} loads, from the loss until Ready and current again: {Distribution(loads.Select(load => load.Whole))}",
        $"  until it stops serving the old data: {Distribution(loads.Select(load => load.StillServing))}",
        $"  then until its maintenance has stopped, up to 16 ms, and the last read of the old data has left: {Distribution(loads.Select(load => load.Leaving))}",
        $"  then until the memory of the old data is given back: {Distribution(loads.Select(load => load.Freeing))}",
        $"  then until the new data is loaded: {Distribution(loads.Select(load => load.Loading))}",
        $"  then until Ready: {Distribution(loads.Select(load => load.Serving))}",
        $"  reads wait, from the old data to Ready: {Distribution(loads.Select(load => load.Whole - load.StillServing))}",
    ];

    // The nearest ranks of the times, and their mean.
    private static string Distribution(IEnumerable<TimeSpan> times)
    {
        var sorted = times.Order().ToArray();
        var median = sorted[(int)Math.Ceiling(0.5 * sorted.Length) - 1];
        var mean = TimeSpan.FromTicks((long)sorted.Average(time => time.Ticks));

        return $"p50 {Milliseconds(median)}, max {Milliseconds(sorted[^1])}, mean {Milliseconds(mean)}";
    }

    private static string Milliseconds(TimeSpan time) => time.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture) + " ms";

    private static Held HeldBy(ReloadingChild child)
    {
        Thread.Sleep(Rest);
        var arena = child.Database.Counters.Arena;

        return new Held(child.Database.Budget.Charged, arena.LiveBytes, (long)arena.Segments * LatticeDatabaseOptions.ArenaSegmentSize);
    }

    private static string Compare(string what, long before, long afterOne, long afterAll)
    {
        var isEqual = before == afterOne && before == afterAll;

        return $"  {what}: {ReadSeries.Number(before)} before the first load, {ReadSeries.Number(afterOne)} after it, {ReadSeries.Number(afterAll)} after {Loads} more; " +
            (isEqual ? "equal" : $"NOT equal, by {ReadSeries.Number(afterOne - before)} after the first and {ReadSeries.Number(afterAll - before)} after the last");
    }

    private readonly record struct Held(long Budget, long Live, long Segments);

    // The parts of one load, one after the other.
    private readonly record struct Load(TimeSpan StillServing, TimeSpan Leaving, TimeSpan Freeing, TimeSpan Loading, TimeSpan Serving)
    {
        public TimeSpan Whole => StillServing + Leaving + Freeing + Loading + Serving;
    }

    // A child of the master, open from its making to its Dispose, that notes when it reaches each step of a load.
    private sealed class ReloadingChild : IDisposable
    {
        private readonly long[] _reached = new long[(int)ReloadStepEnum.Refused + 1];

        private int _loads;

        public ReloadingChild(Uri masterUri)
        {
            Database = EngineDatabase.Create(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = LatticeRoleEnum.Child,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                MasterUri = masterUri,
                OpenTimeout = Bound,
                ReloadReadTimeout = Bound,
                ShortestReconnectPause = TimeSpan.FromMilliseconds(1),
                LongestReconnectPause = TimeSpan.FromMilliseconds(1),
            }, new EngineTestInputs { AtReloadStep = Note });
            var started = Stopwatch.GetTimestamp();
            Database.OpenAsync().AsTask().GetAwaiter().GetResult();
            FirstOpen = Stopwatch.GetElapsedTime(started);
        }

        public EngineDatabase Database { get; }

        public TimeSpan FirstOpen { get; }

        // The loads after the one of the open.
        public int Loads => Volatile.Read(ref _loads);

        public bool IsCurrent(ulong published) =>
            Database.GetLocalStatus() is { State: LatticeDatabaseStateEnum.Ready, Position: { } position } && position.Sequence >= published;

        // Of a child that is back from it.
        public Load LastLoad(long lost, long ready) => new(
            Stopwatch.GetElapsedTime(lost, At(ReloadStepEnum.Marked)),
            Stopwatch.GetElapsedTime(At(ReloadStepEnum.Marked), At(ReloadStepEnum.Swept)),
            Stopwatch.GetElapsedTime(At(ReloadStepEnum.Swept), At(ReloadStepEnum.Freed)),
            Stopwatch.GetElapsedTime(At(ReloadStepEnum.Freed), At(ReloadStepEnum.CaughtUp)),
            Stopwatch.GetElapsedTime(At(ReloadStepEnum.CaughtUp), ready));

        public void Dispose() => Database.Dispose();

        private long At(ReloadStepEnum step) => Volatile.Read(ref _reached[(int)step]);

        private void Note(ReloadStepEnum step)
        {
            Volatile.Write(ref _reached[(int)step], Stopwatch.GetTimestamp());

            if (step == ReloadStepEnum.Published)
            {
                Interlocked.Increment(ref _loads);
            }
        }
    }
}
