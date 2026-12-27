using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The scenario child-reload-pressure: whether a child that has to load the database comes back while the application goes on
// writing. The master keeps what is published during the load within PendingDeliveryByteLimit and SlowPeerTimeout. When the
// writes fill the one or outlast the other before the child has confirmed anything, the master gives the child up, and its
// load begins again.
//
// The master is the database of the read scenarios (UserDatabase) with the number of users given on the command line,
// MemoryOnly, accepting children on the loopback interface. Its limits are the default ones, but it keeps the outcomes of
// writes for one minute instead of 15 (OperationRetention), as a run of this length would fill the memory with them; they
// are most of the budget that a line reports. The child is in the same process and has the default options, its pauses
// between two attempts too. The writers are 16 threads that replace users with the values they have, at a pace that does not
// wait for the master.
//
// It reports:
// - for each pace, 5 reloads. The child loses its claim as after a burst: its application stands still while 16 callers write
//   without a pause, until the master has given it up. From then on the writers have the pace of the line, and the time counts
//   until the child is Ready and connected. Then whether it stays so for 5 s. A child whose claim ends late in its load has
//   everything up to LoadEnd: it is Ready for a moment, without a master, and loads again. That does not count as back, and
//   the time without data counts from the last time the child let go of its data;
// - the changes a second that the writers reached while the child was not back, over the time that the line gives for it or
//   over the 60 s of a try that ended without it, for each reload too. Apart from them those of the 5 s after it: a load slows
//   the writers down, and it has to hold against what they reach during it;
// - the pace at which a load of this size just fits, from the time of a reload without a writer: the limit, divided by that
//   time and by the bytes of a change;
// - for each pace, 3 first opens. A load that is lost ends the open and the instance, and the scenario opens another at once.
//   The time counts until a child is Ready and connected, and so does the pace; one that was Ready without a claim goes on by
//   itself;
// - the reloads and the opens at the highest pace once more, with a master whose PendingDeliveryByteLimit is raised to twice
//   what is written at that pace during a reload without a writer, and at least to twice the default. Twice, because the
//   writes make a load slower.
// A child that is not back within 60 s is a result, and the line ends with it.
//
// Both sides run in one process on the loopback interface, so the writers, the master and the child share the processors. On
// the development machine a run takes six minutes with 121,000 users and ten with a million.
internal static class ChildReloadPressureScenario
{
    public const string Name = "child-reload-pressure";

    private const int Tries = 5;

    private const int Opens = 3;

    private const long MiB = 1024 * 1024;

    // The changes measured for the bytes of one.
    private const int Changes = 1_000;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Staying = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan BetweenLooks = TimeSpan.FromMilliseconds(1);

    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(1);

    private const int HighestPace = 100_000;

    // The changes a second; null for no writer, which comes first: the raised limit follows from it.
    private static readonly int?[] Paces = [null, 200, 10_000, 50_000, HighestPace];

    public static IReadOnlyList<string> Run(int count)
    {
        var lines = new List<string>();
        long raised;

        using (var users = Load(count, byteLimit: null))
        {
            var tail = users.Database.Parts!.Delivery;
            lines.Add(users.Fixture);
            lines.Add($"{users.Loaded}; listening at {users.ListenUri}");
            lines.Add($"Master: {ReadSeries.Number(users.Count)} users, {ReadSeries.Number(users.Counters.Arena.LiveBytes)} bytes live in the arena; {nameof(LatticeDatabaseOptions.PendingDeliveryByteLimit)} {InMiB(tail.ByteLimit)}, {nameof(LatticeDatabaseOptions.SlowPeerTimeout)} {tail.PeerTimeout.TotalSeconds} s");
            lines.Add("");

            var (reloads, writtenDuringAReload) = Reloads(users);
            raised = 2 * Math.Max(tail.ByteLimit, writtenDuringAReload);
            lines.AddRange(reloads);
            lines.Add("");
            lines.AddRange(Paces.SelectMany(rate => FirstOpens(users, rate)));
            lines.Add("");
        }

        using (var users = Load(count, raised))
        {
            using (var child = NewChild(users))
            {
                lines.AddRange(Reloads(users, child, HighestPace, BytesOfAChange(users, child)).Lines);
            }

            lines.AddRange(FirstOpens(users, HighestPace));
        }

        return lines;
    }

    private static UserDatabase Load(int count, long? byteLimit)
    {
        var users = UserDatabase.Load(listenUri: new Uri("lattice://127.0.0.1:0"), pendingDeliveryByteLimit: byteLimit, count: count);
        users.Database.ChangeOperationRetention(Retention);

        return users;
    }

    private static ReloadingChild NewChild(UserDatabase users) => new(ChildUnderWritesScenario.ChildOptions(users.ListenUri!));

    // The lines of all paces, and the bytes of history written at the highest pace in the time of a reload without a writer.
    private static (List<string> Lines, long WrittenDuringAReload) Reloads(UserDatabase users)
    {
        using var child = NewChild(users);
        var lines = new List<string>();
        var bytes = BytesOfAChange(users, child);
        var written = 0L;

        // The first load of a child takes longer than the ones after it.
        _ = Reload(users, child, rate: null);

        foreach (var rate in Paces)
        {
            var (tries, report) = Reloads(users, child, rate, bytes);
            lines.AddRange(report);

            if (rate is null)
            {
                var time = tries.Average(reload => reload.WithoutData.TotalSeconds);
                written = (long)(HighestPace * bytes * time);
                lines.Add($"  computed from the mean time without data, {ReadSeries.Number((long)bytes)} bytes of history a change and the limit: a load just fits at {ReadSeries.Number((long)(users.Database.Parts!.Delivery.ByteLimit / time / bytes))} changes a second");
            }
        }

        return (lines, written);
    }

    private static (List<ReloadTry> Tries, List<string> Lines) Reloads(UserDatabase users, ReloadingChild child, int? rate, double bytes)
    {
        var tries = new List<ReloadTry>();

        do
        {
            tries.Add(Reload(users, child, rate));
        }
        while (tries.Count < Tries && tries[^1].Back is not null);

        var back = tries.Where(reload => reload.Back is not null).ToList();
        var limit = users.Database.Parts!.Delivery.ByteLimit;
        var lines = new List<string>
        {
            $"Reloads, {Pace(rate, tries, bytes)}, limit {InMiB(limit)}: back in {back.Count} of {tries.Count}, still connected {Staying.TotalSeconds} s later in {back.Count(reload => reload.Stayed)}",
        };

        if (back.Count > 0)
        {
            lines.Add($"  until Ready and connected: {ChildReloadScenario.Distribution(back.Select(reload => reload.Back!.Value))}; loads begun {string.Join(", ", back.Select(reload => reload.LoadsBegun))}{PaceOfEach(rate, back)}");
            lines.Add($"  without data, from the last time the child let go of its data: {ChildReloadScenario.Distribution(back.Select(reload => reload.WithoutData))}; of it from LoadEnd to Ready: {ChildReloadScenario.Distribution(back.Select(reload => reload.AfterLoadEnd))}");
        }

        lines.AddRange(tries.Where(reload => reload.Back is null).Select(reload => $"  not back within {Bound.TotalSeconds} s, {reload.LoadsBegun} loads begun, {reload.LoadsEnded} of them ended Ready without a claim{PaceWithin(rate, reload.PaceUntilBack)}"));
        lines.Add($"  {Held([.. tries.Select(reload => reload.Watch)])}");

        return (tries, lines);
    }

    private static ReloadTry Reload(UserDatabase users, ReloadingChild child, int? rate)
    {
        var loads = child.Loads;
        var lost = LoseTheClaim(users, child);
        var watch = new DeliveryWatch(users.Database);
        ReloadTry result;

        using (var writers = rate is { } pace ? new UserWriters(users, pace) : null)
        {
            var back = LookUntil(watch, lost, Bound, () => watch.IsConnected && child.Loads > loads && IsFollowing(child.Database));
            var paceUntilBack = PaceSince(lost, writers, before: 0);
            var (looked, written) = (Stopwatch.GetTimestamp(), writers?.Changes ?? 0);
            var begun = watch.LoadsBegun;
            var ended = child.Loads - loads;
            var (withoutData, afterLoadEnd) = back is null ? default : (child.WithoutData, child.Database.CatchUp!.Value.Duration);
            var stayed = back is not null && Stays(watch);
            double? paceAfter = back is null ? null : PaceSince(looked, writers, written);

            result = new ReloadTry(back, withoutData, afterLoadEnd, begun, ended, stayed, paceUntilBack, paceAfter, watch);
        }

        // Without a writer the child comes back, and a connection that has served it for a while begins its pauses again.
        if (LookUntil(watch, Stopwatch.GetTimestamp(), DeliveryChecks.Bound, () => watch.IsConnected && IsFollowing(child.Database)) is null)
        {
            throw new TimeoutException($"The child was not back within {DeliveryChecks.Bound} without a writer: {child.Database.GetLocalStatus()}.");
        }

        if (!result.Stayed)
        {
            Thread.Sleep(Staying);
        }

        DeliveryChecks.WaitForDrain(users.Database, children: 1);

        return result;
    }

    // As a burst does it that the child cannot follow. Returns when the master gave it up, before the child goes on.
    private static long LoseTheClaim(UserDatabase users, ReloadingChild child)
    {
        using var held = child.Database.SuspendApplying();
        using var burst = new UserWriters(users, rate: 0);
        var started = Stopwatch.GetTimestamp();

        while (DeliveryChecks.Connected(users.Database) > 0)
        {
            if (Stopwatch.GetElapsedTime(started) > DeliveryChecks.Bound)
            {
                throw new TimeoutException($"The master did not give up the child within {DeliveryChecks.Bound}.");
            }

            Thread.Sleep(BetweenLooks);
        }

        return Stopwatch.GetTimestamp();
    }

    private static bool IsFollowing(ILatticeDatabase child) =>
        child.GetLocalStatus() is { State: LatticeDatabaseStateEnum.Ready, Connection: LatticeConnectionStateEnum.Connected };

    // Whether the child that is connected now keeps its claim for the time of Staying.
    private static bool Stays(DeliveryWatch watch)
    {
        var lost = watch.Lost;

        return LookUntil(watch, Stopwatch.GetTimestamp(), Staying, () => watch.Lost > lost) is null;
    }

    private static List<string> FirstOpens(UserDatabase users, int? rate)
    {
        var tries = new List<OpenTry>();

        do
        {
            tries.Add(FirstOpen(users, rate));
        }
        while (tries.Count < Opens && tries[^1].Ready is not null);

        var ready = tries.Where(open => open.Ready is not null).ToList();
        var limit = users.Database.Parts!.Delivery.ByteLimit;
        var lines = new List<string>
        {
            $"First opens, {Pace(rate)}{Reached(rate, tries.Average(open => open.Pace))}, limit {InMiB(limit)}: Ready and connected in {ready.Count} of {tries.Count}, still connected {Staying.TotalSeconds} s later in {ready.Count(open => open.Stayed)}",
        };

        if (ready.Count > 0)
        {
            lines.Add($"  until Ready and connected: {ChildReloadScenario.Distribution(ready.Select(open => open.Ready!.Value))}; opens {string.Join(", ", ready.Select(open => open.Opens))}; loads begun {string.Join(", ", ready.Select(open => open.LoadsBegun))}");
        }

        lines.AddRange(tries.Where(open => open.Ready is null).Select(open => $"  not Ready and connected within {Bound.TotalSeconds} s, {open.Opens} opens, {open.LoadsBegun} loads begun{PaceWithin(rate, open.Pace)}"));
        lines.Add($"  {Held([.. tries.Select(open => open.Watch)])}");

        return lines;
    }

    private static OpenTry FirstOpen(UserDatabase users, int? rate)
    {
        try
        {
            using var writers = rate is { } changes ? new UserWriters(users, changes) : null;
            Thread.Sleep(StepWindow.WarmUp);

            var watch = new DeliveryWatch(users.Database);
            var started = Stopwatch.GetTimestamp();
            var before = writers?.Changes ?? 0;
            using var deadline = new CancellationTokenSource(Bound);

            for (var opens = 1; ; opens++)
            {
                using var child = LatticeDatabase.Create(ChildUnderWritesScenario.ChildOptions(users.ListenUri!, openTimeout: Bound));
                var open = child.OpenAsync(deadline.Token).AsTask();
                LookUntil(watch, started, 2 * Bound, () => open.IsCompleted);

                if (open.IsCompletedSuccessfully)
                {
                    var ready = LookUntil(watch, started, Bound, () => watch.IsConnected && IsFollowing(child));
                    var pace = PaceSince(started, writers, before);
                    var begun = watch.LoadsBegun;

                    return new OpenTry(ready, opens, begun, Stayed: ready is not null && Stays(watch), pace, watch);
                }

                if (deadline.IsCancellationRequested)
                {
                    return new OpenTry(null, opens, watch.LoadsBegun, Stayed: false, PaceSince(started, writers, before), watch);
                }

                if (open.Exception?.InnerException is not LatticeException { Error: LatticeErrorEnum.Unavailable })
                {
                    throw new InvalidOperationException("The open of a child ended for another reason than its master.", open.Exception);
                }
            }
        }
        finally
        {
            DeliveryChecks.WaitForDrain(users.Database, children: 0);
        }
    }

    // The time from the start given until what is waited for is true, or null when the bound has passed.
    private static TimeSpan? LookUntil(DeliveryWatch watch, long started, TimeSpan bound, Func<bool> isTrue)
    {
        while (true)
        {
            watch.Look();
            var elapsed = Stopwatch.GetElapsedTime(started);

            if (isTrue())
            {
                return elapsed;
            }

            if (elapsed > bound)
            {
                return null;
            }

            Thread.Sleep(BetweenLooks);
        }
    }

    // The changes a second from the time given, when the writers had made the number given or did not exist yet. The number is
    // read inside the time at both ends, so a thread that is held between two reads never makes the pace too high.
    private static double PaceSince(long started, UserWriters? writers, long before) =>
        ((writers?.Changes ?? 0) - before) / Stopwatch.GetElapsedTime(started).TotalSeconds;

    // What one change adds to the history that the master keeps for a child that confirms nothing.
    private static double BytesOfAChange(UserDatabase users, ReloadingChild child)
    {
        DeliveryChecks.WaitForDrain(users.Database, children: 1);
        long pending;

        using (child.Database.SuspendApplying())
        {
            for (var change = 0; change < Changes; change++)
            {
                users.ReplaceNext();
            }

            pending = users.Counters.PendingDeliveryBytes;
        }

        DeliveryChecks.WaitForDrain(users.Database, children: 1);

        return (double)pending / Changes;
    }

    private static string Held(List<DeliveryWatch> watches) =>
        $"loads lost to the byte limit {watches.Sum(watch => watch.LostToTheByteLimit)}, to the timeout {watches.Sum(watch => watch.LostToTheTimeout)}, otherwise {watches.Sum(watch => watch.LostOtherwise)}; " +
        $"peaks of the master: pending {InMiB(watches.Max(watch => watch.PeakPending))}, its buffers {InMiB(watches.Max(watch => watch.PeakBuffers))}, memory budget {InMiB(watches.Max(watch => watch.PeakCharged))}";

    // The means of the reloads.
    private static string Pace(int? rate, List<ReloadTry> tries, double bytes)
    {
        if (rate is null)
        {
            return Pace(rate);
        }

        var reached = tries.Average(reload => reload.PaceUntilBack);
        var after = tries.Average(reload => reload.PaceAfter) is { } pace ? $"; {ReadSeries.Number((long)pace)} after it" : "";

        return $"{Pace(rate)}{Reached(rate, reached)}, {InMiB((long)(reached * bytes))} of history a second{after}";
    }

    private static string Reached(int? rate, double reached) =>
        rate is null ? "" : $", {ReadSeries.Number((long)reached)} reached while the child was not there";

    private static string PaceOfEach(int? rate, List<ReloadTry> back) =>
        rate is null ? "" : $"; changes a second until then {string.Join("; ", back.Select(reload => ReadSeries.Number((long)reload.PaceUntilBack)))}";

    private static string PaceWithin(int? rate, double pace) =>
        rate is null ? "" : $", {ReadSeries.Number((long)pace)} changes a second in that time";

    private static string Pace(int? rate) => rate is { } pace ? $"{ReadSeries.Number(pace)} changes a second" : "no writer";

    private static string InMiB(long bytes) => ((double)bytes / MiB).ToString("N1", CultureInfo.InvariantCulture) + " MiB";

    // The time until the child was Ready and connected, null when it was not within the bound, and the loads by then: those
    // begun, and those after which the child was Ready. The paces are the changes a second until then, or within the bound,
    // and while the child was looked at after it.
    private readonly record struct ReloadTry(
        TimeSpan? Back, TimeSpan WithoutData, TimeSpan AfterLoadEnd, int LoadsBegun, int LoadsEnded, bool Stayed, double PaceUntilBack, double? PaceAfter, DeliveryWatch Watch);

    private readonly record struct OpenTry(TimeSpan? Ready, int Opens, int LoadsBegun, bool Stayed, double Pace, DeliveryWatch Watch);
}
