using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Reads;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The scenario child-return: how long a child that lost its connection is without its master, while the master
// still holds what the child lacks, and what the losses cost the reads of the child.
//
// The master is the database of the read scenarios (UserDatabase), MemoryOnly, accepting children on the
// loopback interface; one child in the same process follows it. Both have the default options, but for the
// pauses of the child: both are 1 ms, so that every loss, 20 ms after a return, is followed by an attempt at
// once, as the first loss of a child is with the defaults. A loss resets the connection from the side of the
// master, which goes on: the child finds it broken and comes back by itself. It is made under three loads of
// the master: idle, the ordinary profile of 200 changes a second, and the full rate of one caller that awaits
// each write (UserWriter).
//
// For each load, beside one reader by key on the child, every 64th read timed:
// - no loss, for five seconds, the line the reads are read against;
// - 200 losses, each 20 ms after the child had caught up from the one before. For each: the time from the cut
//   to Connected, the time from the cut until the child has also applied the position the master had
//   published at the cut, and the transactions the child lacked when it began to follow again, which the
//   resume had to send. How many losses ended in a resume, and how many in ReloadRequired, after which the
//   load goes on with a new child.
// A child that is not back within 30 s is reported, and that load ends there.
//
// Both sides run in one process on the loopback interface, so a time holds no delay of a network, and a cut is
// noticed by both sides at once. A run takes about a minute.
internal static class ChildReturnScenario
{
    public const string Name = "child-return";

    private const int Losses = 200;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan BetweenLosses = TimeSpan.FromMilliseconds(20);

    private static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(0.5);

    private static readonly TimeSpan NoLoss = TimeSpan.FromSeconds(5);

    // The changes a second of the writer: none without one, and zero at its full rate.
    private static readonly (string Name, int? Rate)[] Loads =
        [("idle", null), ("the ordinary profile of 200 changes a second", 200), ("the full rate of one caller", 0)];

    public static IReadOnlyList<string> Run()
    {
        Socket? accepted = null;
        using var users = UserDatabase.Load(listenUri: new Uri("lattice://127.0.0.1:0"), inputs: new EngineTestInputs
        {
            // The one place that gives the socket of a child: it answers as the engine would without it.
            DescriptorNumber = socket =>
            {
                Volatile.Write(ref accepted, socket);
                return socket.Handle;
            },
        });

        var keys = users.Keys(ReadByKeyScenario.KeySeed, ReadSeries.Reads);
        var lines = new List<string>
        {
            users.Fixture,
            $"{users.Loaded}; listening at {users.ListenUri}",
            $"One reader on the child, of keys drawn from 1 to {ReadSeries.Number(users.Count)} with seed {ReadByKeyScenario.KeySeed}, every {ReaderGroup.TimedEvery}th read timed; {Losses} losses for each load",
            "",
        };

        foreach (var (load, rate) in Loads)
        {
            using (var writer = rate is { } changes ? new UserWriter(users, changes) : null)
            {
                lines.AddRange(Load(users, keys, () => Volatile.Read(ref accepted)!.Close(0)).Select(line => $"Master at {load}: {line}"));
            }

            DeliveryChecks.WaitForDrain(users.Database, children: 0);
            lines.Add("");
        }

        return lines;
    }

    private static List<string> Load(UserDatabase users, long[] keys, Action cut)
    {
        var lines = new List<string>();
        var losses = new List<Loss>();
        var reads = new List<string>();
        var reloads = 0;
        var child = new FollowingChild(users);
        ReaderGroup? readers = null;

        try
        {
            _ = Reads(child, keys, WarmUp);
            lines.Add($"reads of the child with no loss: {Reads(child, keys, NoLoss)}");
            readers = Readers(child, keys);

            for (var number = 1; number <= Losses; number++)
            {
                Thread.Sleep(BetweenLosses);

                var (loss, reason) = Lose(users, child, cut);
                if (loss is { } ended)
                {
                    losses.Add(ended);
                }
                else if (reason == LatticeStatusReasonEnum.ReloadRequired)
                {
                    reloads++;
                    reads.Add(readers.Stop());
                    child.Dispose();
                    child = new FollowingChild(users);
                    readers = Readers(child, keys);
                }
                else
                {
                    lines.Add($"the child was not back within {Bound.TotalSeconds} s of loss {number}, for {reason}; this load ends here");
                    break;
                }
            }

            reads.Add(readers.Stop());
            lines.Add($"{losses.Count + reloads} losses: {losses.Count} ended in a resume, {reloads} in {LatticeStatusReasonEnum.ReloadRequired}");
            if (losses.Count > 0)
            {
                lines.Add($"from the cut to {LatticeConnectionStateEnum.Connected}: {Distribution(losses.Select(loss => loss.Connected.TotalMilliseconds), "F2", " ms")}");
                lines.Add($"from the cut until the child had also applied the position published at the cut: {Distribution(losses.Select(loss => loss.CaughtUp.TotalMilliseconds), "F2", " ms")}");
                lines.Add($"transactions a resume had to send: {Distribution(losses.Select(loss => (double)loss.Lacked), "N0", "")}");
            }

            lines.Add($"reads of the child during the losses: {string.Join(" | after a new load: ", reads)}");
            return lines;
        }
        finally
        {
            readers?.Dispose();
            child.Dispose();
        }
    }

    // Cuts the connection and waits until the child has caught up over the next one. No loss when it did not come back:
    // it needs a new load, or its time is up.
    private static (Loss? Loss, LatticeStatusReasonEnum Reason) Lose(UserDatabase users, FollowingChild child, Action cut)
    {
        var follows = child.Follows;
        var published = users.Position.Sequence;
        var started = Stopwatch.GetTimestamp();
        cut();

        TimeSpan? connected = null;
        var look = TimeSpan.Zero;
        while (true)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (connected is null && child.Follows > follows && child.Database.GetLocalStatus().Connection == LatticeConnectionStateEnum.Connected)
            {
                connected = Stopwatch.GetElapsedTime(started);
            }

            if (connected is { } back && child.Database.Position.Sequence >= published)
            {
                return (new Loss(back, Stopwatch.GetElapsedTime(started), child.Lacked), LatticeStatusReasonEnum.None);
            }

            // Its status is asked for once a millisecond: it says that the child needs a load.
            if (elapsed > look)
            {
                look = elapsed + TimeSpan.FromMilliseconds(1);
                var reason = child.Database.GetLocalStatus().Reason;
                if (reason == LatticeStatusReasonEnum.ReloadRequired || elapsed > Bound)
                {
                    return (null, reason);
                }
            }

            Thread.SpinWait(20);
        }
    }

    private static ReaderGroup Readers(FollowingChild child, long[] keys) => new(child.Database.Set<FixtureUser>(), keys, readers: 1);

    private static string Reads(FollowingChild child, long[] keys, TimeSpan window)
    {
        using var readers = Readers(child, keys);

        Thread.Sleep(window);

        return readers.Stop();
    }

    // The nearest ranks of the values.
    private static string Distribution(IEnumerable<double> values, string format, string unit)
    {
        var sorted = values.Order().ToArray();

        string At(double fraction) =>
            sorted[(int)Math.Ceiling(fraction * sorted.Length) - 1].ToString(format, CultureInfo.InvariantCulture) + unit;

        return $"p50 {At(0.50)}, p99 {At(0.99)}, max {At(1)}";
    }

    // One loss that ended in a resume.
    private readonly record struct Loss(TimeSpan Connected, TimeSpan CaughtUp, long Lacked);

    // A child of the master, open from its making to its Dispose, that counts how often it began to follow and says what
    // it lacked when it last did.
    private sealed class FollowingChild : IDisposable
    {
        private int _follows;

        private long _lacked;

        public FollowingChild(UserDatabase users)
        {
            Database = EngineDatabase.Create(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = LatticeRoleEnum.Child,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                MasterUri = users.ListenUri,
                ShortestReconnectPause = TimeSpan.FromMilliseconds(1),
                LongestReconnectPause = TimeSpan.FromMilliseconds(1),
            }, new EngineTestInputs
            {
                BeforeChildFollowing = () =>
                {
                    Volatile.Write(ref _lacked, (long)(users.Position.Sequence - Database!.Position.Sequence));
                    Interlocked.Increment(ref _follows);
                },
            });
            Database.OpenAsync().AsTask().GetAwaiter().GetResult();
        }

        public EngineDatabase Database { get; }

        public int Follows => Volatile.Read(ref _follows);

        public long Lacked => Volatile.Read(ref _lacked);

        public void Dispose() => Database.Dispose();
    }
}
