using System.Diagnostics;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp.Probes;

// The promises of the default times over a real clock, minutes for each case, so they run by hand: LATTICE_SILENT_RUNS says how
// often. What a master rides out, it rides out every time: one that is Faulted inside the promise is a finding.
[Collection<EncryptedServerCollection>]
public sealed class SilentPathProbes(EncryptedServer encrypted)
{
    private const int Small = 1024;
    private const int Large = 8 * 1024 * 1024;
    private const string WriteBegins = "the write of the row: begins";

    private static readonly LatticeDatabaseOptions Defaults = new();
    private static readonly int Runs = LongRun.Number("LATTICE_SILENT_RUNS", 0);
    private static readonly int FirstSeed = LongRun.Number("LATTICE_SILENT_FIRST_SEED", 1);

    // What a busy machine may add to a time that the clock of the engine holds exactly.
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    // A master is Faulted so long after the first question that got no answer, and no earlier.
    private static readonly TimeSpan Promised = Defaults.PersistenceAttemptTimeout + Defaults.PersistenceRecoveryTimeout;

    // The longest silence inside the promise, from the first question without an answer until the path was back for certain. A
    // master tries to connect every 3 seconds at least, so after 31 of its 35 a try is left and the time to finish it. From
    // the last answer it is one interval of the check more: an idle master asks only then.
    private static readonly TimeSpan Longest = Defaults.PersistenceRecoveryTimeout + TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestSinceAnswer = Longest + Defaults.LeadershipCheckInterval;

    // The rows of a store that comes back just before the window ends.
    private static readonly TimeSpan Away = TimeSpan.FromSeconds(28);
    private static readonly TimeSpan BackShortly = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan BackLonger = TimeSpan.FromSeconds(6);

    // The longest pause between two tries to connect is as long as the short return, so a master can miss that one. While this
    // is true such a run fails; otherwise it is only told.
    private static readonly bool IsShortReturnJudged = true;

    // How late a question may be seen here after the engine began to count its time.
    private static readonly TimeSpan SeenLate = TimeSpan.FromSeconds(0.5);

    // How much a timer may end before its time.
    private static readonly TimeSpan Rounding = TimeSpan.FromSeconds(0.1);

    public static bool LaneEnabled => Runs > 0;

    [Theory(Skip = "Started by hand; LATTICE_SILENT_RUNS says how often.", SkipUnless = nameof(LaneEnabled))]
    [InlineData(Small, false)]
    [InlineData(Small, true)]
    [InlineData(Large, false)]
    [InlineData(Large, true)]
    public Task A_master_that_writes_rides_out_a_path_that_is_silent_for_the_whole_recovery_wait(int bytes, bool tls) =>
        RepeatAsync($"rides_{bytes}_{tls}", tls, Defaults.PersistenceRecoveryTimeout, async (path, master, run) =>
        {
            await UntilAnyMomentAsync(run);
            await path.CutAsync();
            var write = PutAsync(master, run, bytes);
            await Task.Delay(Defaults.PersistenceRecoveryTimeout);
            await path.MendAsync();
            await write.WaitAsync(TestWait.Bound);
        });

    [Theory(Skip = "Started by hand; LATTICE_SILENT_RUNS says how often.", SkipUnless = nameof(LaneEnabled))]
    [InlineData(false)]
    [InlineData(true)]
    public Task An_idle_master_rides_out_a_path_that_is_silent_for_the_whole_recovery_wait(bool tls) =>
        RepeatAsync($"idle_{tls}", tls, Defaults.PersistenceRecoveryTimeout, async (path, _, run) =>
        {
            await UntilAnyMomentAsync(run);
            await path.CutAsync();
            await Task.Delay(Defaults.PersistenceRecoveryTimeout);
            await path.MendAsync();
        });

    // The connection never comes back, and new ones reach the store all the time, as when a router has forgotten it. The server
    // learns of it after some 10 seconds and frees the store then.
    [Theory(Skip = "Started by hand; LATTICE_SILENT_RUNS says how often.", SkipUnless = nameof(LaneEnabled))]
    [InlineData(Small, false)]
    [InlineData(Small, true)]
    [InlineData(Large, false)]
    [InlineData(Large, true)]
    public Task A_master_whose_connection_is_lost_for_good_goes_on_over_a_new_one(int bytes, bool tls)
    {
        return RepeatAsync($"lost_{bytes}_{tls}", tls, TimeSpan.Zero, async (path, master, run) =>
        {
            await UntilAnyMomentAsync(run);
            var process = await path.LeaderAsync(path.Store);

            // A large write is cut in its middle, so that the server waits for the rest of it.
            Task? write = null;
            if (bytes == Large)
            {
                var silent = path.SilentAtByteAsync(bytes / 4);
                write = PutAsync(master, run, bytes);
                await silent.WaitAsync(TestWait.Bound);
            }

            await path.LoseAsync();
            try
            {
                write ??= PutAsync(master, run, bytes);
                await Task.Delay(TimeSpan.FromSeconds(10));
                await path.NoticeAsync(process);
                Assert.Null(await Eventually.EndsAsync(write));
            }
            finally
            {
                // A master that still waits for its call would not end.
                path.EndLost();
            }
        });
    }

    // The store comes back just before the window ends, again and again.
    [Theory(Skip = "Started by hand; LATTICE_SILENT_RUNS says how often.", SkipUnless = nameof(LaneEnabled))]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_master_rides_out_28_seconds_of_silence_and_3_of_a_path_again_and_again(bool tls) => ComesBackAsync($"back3_{tls}", tls, BackShortly);

    [Theory(Skip = "Started by hand; LATTICE_SILENT_RUNS says how often.", SkipUnless = nameof(LaneEnabled))]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_master_rides_out_28_seconds_of_silence_and_6_of_a_path_again_and_again(bool tls) => ComesBackAsync($"back6_{tls}", tls, BackLonger);

    // A silence without an end: another master takes the store, and the first one is never heard with an old value after its time,
    // which an idle master has one interval of its check later.
    [Theory(Skip = "Started by hand; LATTICE_SILENT_RUNS says how often.", SkipUnless = nameof(LaneEnabled))]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(Small, false)]
    [InlineData(Small, true)]
    [InlineData(Large, false)]
    [InlineData(Large, true)]
    public async Task A_replaced_master_answers_nothing_after_its_time_and_its_writes_and_its_close_have_ended(int bytes, bool tls)
    {
        for (var run = FirstSeed; run < FirstSeed + Runs; run++)
        {
            var store = $"replaced_{bytes}_{tls}_{run}".ToLowerInvariant();
            await using var path = await SilentPath.OfAsync(encrypted, tls);
            await using var master = await OpenAsync(path.ConnectionString, store, path);
            try
            {
                await PutAsync(master, 1, 1);
                var process = await path.LeaderAsync(store);

                // From before the cut, so that a late command makes the time look longer and never shorter.
                var begin = path.Now;
                await path.CutAsync();
                var write = bytes == 0 ? Task.CompletedTask : PutAsync(master, 2, bytes);
                var behind = bytes == 0 ? Task.CompletedTask : PutAsync(master, 3, 1);

                await Task.Delay(TimeSpan.FromSeconds(10));
                await path.NoticeAsync(process);
                await using var second = await OpenAsync(path.Beside, store);
                await PutAsync(second, 1, 2);
                var taken = path.Now - begin;

                var time = Defaults.PersistenceAttemptTimeout + Defaults.PersistenceRecoveryTimeout + (bytes == 0 ? Defaults.LeadershipCheckInterval : TimeSpan.Zero);
                await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The replaced master still answers.");
                var (answer, question) = path.LastHeard(path.Now);
                var faulted = path.Now - begin;
                var sinceQuestion = begin + faulted - question;
                Assert.Throws<LatticeException>(() => master.Set("Blob").Get(1L));
                await Eventually.EndsAsync(write);
                await Eventually.EndsAsync(behind);
                var closing = Stopwatch.StartNew();
                await Eventually.EndsAsync(OwnThread.Run(() => master.CloseAsync()));
                Tell($"{store}: another master led after {taken.TotalSeconds:F1} s, Faulted after {faulted.TotalSeconds:F1} s, "
                    + $"{(begin + faulted - answer).TotalSeconds:F1} after the last answer and {sinceQuestion.TotalSeconds:F1} after the first question without one, "
                    + $"closed in {closing.Elapsed.TotalSeconds:F1} s");
                if (sinceQuestion > Promised + TimeSpan.FromSeconds(1))
                {
                    foreach (var line in path.HistorySince(begin))
                    {
                        Tell($"{store} at {line}");
                    }
                }

                Assert.InRange(faulted, TimeSpan.Zero, time + Slack);
                Assert.InRange(closing.Elapsed, TimeSpan.Zero, Defaults.OpenTimeout + (2 * Defaults.PersistenceAttemptTimeout) + Slack);
            }
            finally
            {
                // A master that still waits for its call would not end.
                await path.MendAsync();
            }
        }
    }

    // The write begins at any moment of the first seconds of silence. The tries to connect follow its rhythm, and with a write at
    // the cut each run would meet the same moments of the path again.
    private Task ComesBackAsync(string name, bool tls, TimeSpan back) =>
        RepeatAsync(name, tls, Away, async (path, master, run) =>
        {
            await path.CutAsync();
            var write = WriteAsync();
            for (var absence = 1; ; absence++)
            {
                await Task.Delay(Away);
                await path.MendAsync();
                await Task.Delay(back);
                if (absence == 5 || master.State != LatticeDatabaseStateEnum.Ready)
                {
                    break;
                }

                await path.CutAsync();
            }

            await write.WaitAsync(TestWait.Bound);

            async Task WriteAsync()
            {
                await UntilAnyMomentAsync(run);
                path.Note(WriteBegins);
                await PutAsync(master, run, Small);
                path.Note("the write of the row: settled");
            }
        }, back);

    // Each run on the same master while it leads its store, and on a new one with another store after a run that did not hold, so
    // that a row always says how many of its runs did. A run that does not count (Judge) is told and done again, in all as
    // often as the row has runs.
    private async Task RepeatAsync(string name, bool tls, TimeSpan away, Func<SilentPath, ILatticeDatabase, int, Task> absence, TimeSpan back = default)
    {
        await using var path = await SilentPath.OfAsync(encrypted, tls);
        var failures = new List<string>();
        var (counted, others, opened) = (0, 0, 0);
        ILatticeDatabase? master = null;
        while (counted < Runs && others <= Runs && !path.IsCut)
        {
            if (master is null)
            {
                master = await OpenAsync(path.ConnectionString, $"{name}_{++opened}".ToLowerInvariant(), path);
                await PutAsync(master, 0, 1);
            }

            var (counts, failure) = await RunAsync(path, master, name, FirstSeed + counted, away, back, absence);
            counted += counts ? 1 : 0;
            others += counts ? 0 : 1;
            if (failure is not null)
            {
                failures.Add(failure);
            }

            if (failure is not null || master.State != LatticeDatabaseStateEnum.Ready)
            {
                await CloseAsync(master);
                master = null;
            }
        }

        if (master is not null)
        {
            await CloseAsync(master);
        }

        if (counted < Runs)
        {
            failures.Add($"Not complete: {counted} of {Runs} runs count.");
        }

        Assert.True(failures.Count == 0, $"{name}: {string.Join(Environment.NewLine, failures)}");

        // A master whose call never returns must not hold the runs after it.
        async Task CloseAsync(ILatticeDatabase ending)
        {
            var close = OwnThread.Run(() => ending.DisposeAsync());
            if (await Record.ExceptionAsync(() => close.WaitAsync(TestWait.Bound)) is { } open)
            {
                failures.Add($"The close of {path.Store} did not end well: {open.Message}");
            }
        }
    }

    // One run, told with its silences: whether it counts, and what it failed with.
    private static async Task<(bool Counts, string? Failure)> RunAsync(SilentPath path, ILatticeDatabase master, string name, int run, TimeSpan away,
        TimeSpan back, Func<SilentPath, ILatticeDatabase, int, Task> absence)
    {
        var begin = path.Now;
        using var ended = new CancellationTokenSource();
        var watching = FaultedAsync(path, master, ended.Token);
        var told = await Record.ExceptionAsync(() => absence(path, master, run))
            ?? await Record.ExceptionAsync(() => PutAsync(master, -run, 1).WaitAsync(TestWait.Bound));
        var end = $"{master.State} after {(path.Now - begin).TotalSeconds:F1} s";
        await ended.CancelAsync();
        if (await watching is { } faulted)
        {
            end = $"Faulted after {(faulted - begin).TotalSeconds:F1} s, {(faulted - path.LastHeard(faulted).Question).TotalSeconds:F1} s after the first question without an answer";
        }

        var silences = path.SilencesSince(begin);
        var isHeld = told is null && master.State == LatticeDatabaseStateEnum.Ready;
        var (verdict, counts, fails) = Judge(path, silences, away, back, await watching, isHeld);
        var write = path.NotedSince(begin, WriteBegins) is { } at && silences is [var first, ..]
            ? $" The write began {(at - first.Cut.Returned).TotalSeconds:F1} s after the cut." : "";
        Tell($"{name}, run {run}: {verdict}. {end}.{write} Silent: {string.Join(", ", silences.Select(Describe))}");
        if (verdict != "held")
        {
            foreach (var line in path.HistorySince(begin))
            {
                Tell($"{name}, run {run} at {line}");
            }
        }

        return (counts, fails ? $"Run {run}: {verdict}. {end}. {told}" : null);
    }

    // What a run shows. Whether it counts is decided by what the path did and never by how the run ended, for one that held as well.
    private static (string Verdict, bool Counts, bool Fails) Judge(
        SilentPath path, IReadOnlyList<SilentPath.Silence> silences, TimeSpan away, TimeSpan back, TimeSpan? faulted, bool isHeld)
    {
        if (faulted is { } at && at - path.LastHeard(at).Question < Promised - SeenLate)
        {
            // An answer does not renew the window of a write, which goes on from the silence before it.
            var before = silences.LastOrDefault(silence => silence.Back.Latest < at && silence.Confirmed is not null);
            return before is not null && at - before.Question >= Promised - SeenLate
                ? ($"RED (b), the store confirmed and a write was not settled before the path was silent again: Faulted {(at - before.Question).TotalSeconds:F1} s "
                    + "after the first question without an answer in the silence before", true, true)
                : ("RED, Faulted too early", true, true);
        }

        var isConfirmed = true;
        string? undecided = null;
        string? easier = null;
        string? unconfirmed = null;
        foreach (var silence in silences)
        {
            // Without a confirmation since the last silence the two add up for the master. How long this one was, the path says.
            var (answer, question) = isConfirmed ? (silence.Answer, silence.Question) : (silence.Cut.Started, silence.Cut.Started);
            var silent = path.Between(silence.Cut.Started, silence.Back.Latest);
            if (silence.Back.Earliest - question > Longest || silence.Back.Earliest - answer > LongestSinceAnswer)
            {
                return ($"set aside, silent for too long {silent}", false, false);
            }

            if (silence.Back.Latest - question > Longest || silence.Back.Latest - answer > LongestSinceAnswer)
            {
                undecided ??= $"UNDECIDED, perhaps silent for too long {silent}";
            }

            if (silence.Back.Latest - answer < away - Rounding)
            {
                easier ??= $"set aside, silent for too short a time {silent}";
            }

            if (silence.Next is not { } next)
            {
                continue;
            }

            var isBack = path.Between(silence.Back.Earliest, next.Returned);
            if (next.Started - silence.Back.Latest < back - Rounding)
            {
                return ($"set aside, the path was back for too short a time {isBack}", false, false);
            }

            if (next.Returned - silence.Back.Earliest > back + TimeSpan.FromSeconds(1))
            {
                easier ??= $"set aside, the path was back for too long {isBack}";
            }

            isConfirmed = silence.Confirmed is not null;
            if (!isConfirmed)
            {
                unconfirmed ??= $"(a), no confirmation while the path was back {isBack}, questions then: {path.QuestionsAfter(silence)}";
            }
        }

        if (undecided is not null)
        {
            return isHeld ? (undecided, false, false) : ($"{undecided}, unexplained", false, true);
        }

        // One that did not hold although the path asked less of it failed all the more.
        if (isHeld)
        {
            return easier is null ? ("held", true, false) : (easier, false, false);
        }

        return unconfirmed is null ? ("RED", true, true)
            : back == BackShortly && !IsShortReturnJudged ? ($"told {unconfirmed}", true, false)
            : ($"RED {unconfirmed}", true, true);
    }

    // The seconds until the path was back, since the last answer and since the first question without one, and what came of the
    // time until the next cut.
    private static string Describe(SilentPath.Silence silence)
    {
        var back = silence.Back.Latest;
        var told = $"{(back - silence.Answer).TotalSeconds:F1}/{(back - silence.Question).TotalSeconds:F1}";
        if (back < silence.Mend.Started || back - silence.Mend.Returned > TimeSpan.FromSeconds(0.3))
        {
            told += $" (the command ran {(silence.Mend.Started - back).TotalSeconds:+0.0;-0.0} to {(silence.Mend.Returned - back).TotalSeconds:+0.0;-0.0} s from the answer to a pulse)";
        }

        if (silence.Next is { } next)
        {
            var confirmed = silence.Confirmed is { } at ? $"confirmed at {(at - back).TotalSeconds:F1}" : "not confirmed";
            told += $" (back {(next.Started - back).TotalSeconds:F1} to {(next.Returned - silence.Back.Earliest).TotalSeconds:F1}, {confirmed})";
        }

        return told;
    }

    // When the master was seen Faulted, null when it was not before the run ended. Nothing tells of the state, so it is asked.
    private static async Task<TimeSpan?> FaultedAsync(SilentPath path, ILatticeDatabase master, CancellationToken ended)
    {
        while (master.State != LatticeDatabaseStateEnum.Faulted)
        {
            if (ended.IsCancellationRequested)
            {
                return null;
            }

            await Task.Delay(10, CancellationToken.None);
        }

        path.Note("Faulted");
        return path.Now;
    }

    // As long as from one check of the leadership to some moment before the next, the same for each run of a number. Steps of the
    // golden ratio spread a few runs evenly; the first random numbers of seeds that follow each other lie close together.
    private static Task UntilAnyMomentAsync(int run) => Task.Delay(run * 0.618034 % 1 * Defaults.LeadershipCheckInterval);

    private static void Tell(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static Task PutAsync(ILatticeDatabase master, long id, int bytes)
    {
        var blobs = master.Set("Blob");
        return blobs.UpsertAsync(Blobs.Blob(blobs, id, bytes)).AsTask();
    }

    private static async Task<ILatticeDatabase> OpenAsync(string connectionString, string store, SilentPath? watched = null)
    {
        ILatticePersistenceProvider provider = new LatticePostgreSqlProvider(connectionString, store);
        provider = watched?.Watch(provider, store) ?? provider;
        return await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = Blobs.Options(provider).Schema,
            CheckpointAge = TimeSpan.FromDays(1),
        });
    }
}
