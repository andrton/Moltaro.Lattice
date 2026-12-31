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

    // The row of a store that comes back just before the window ends.
    private static readonly TimeSpan Away = TimeSpan.FromSeconds(28);
    private static readonly TimeSpan Back = TimeSpan.FromSeconds(3);

    // How late a question may be seen here after the engine began to count its time.
    private static readonly TimeSpan SeenLate = TimeSpan.FromSeconds(0.5);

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
        var store = $"lost_{bytes}_{tls}".ToLowerInvariant();
        return RepeatAsync(store, tls, TimeSpan.Zero, async (path, master, run) =>
        {
            await UntilAnyMomentAsync(run);
            var process = await path.LeaderAsync(store);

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
    public Task A_master_rides_out_28_seconds_of_silence_and_3_of_a_path_again_and_again(bool tls) =>
        RepeatAsync($"back_{tls}", tls, Away, async (path, master, run) =>
        {
            await path.CutAsync();
            var write = PutAsync(master, run, Small);
            for (var absence = 1; ; absence++)
            {
                await Task.Delay(Away);
                await path.MendAsync();
                await Task.Delay(Back);
                if (absence == 5 || master.State != LatticeDatabaseStateEnum.Ready)
                {
                    break;
                }

                await path.CutAsync();
            }

            await write.WaitAsync(TestWait.Bound);
        });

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
            await using var master = await OpenAsync(path.ConnectionString, store);
            try
            {
                await PutAsync(master, 1, 1);
                var process = await path.LeaderAsync(store);

                // From before the cut, so that a late command makes the time look longer and never shorter.
                var watch = Stopwatch.StartNew();
                await path.CutAsync();
                var write = bytes == 0 ? Task.CompletedTask : PutAsync(master, 2, bytes);
                var behind = bytes == 0 ? Task.CompletedTask : PutAsync(master, 3, 1);

                await Task.Delay(TimeSpan.FromSeconds(10));
                await path.NoticeAsync(process);
                await using var second = await OpenAsync(path.Beside, store);
                await PutAsync(second, 1, 2);
                var taken = watch.Elapsed;

                var time = Defaults.PersistenceAttemptTimeout + Defaults.PersistenceRecoveryTimeout + (bytes == 0 ? Defaults.LeadershipCheckInterval : TimeSpan.Zero);
                await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The replaced master still answers.");
                var faulted = watch.Elapsed;
                Assert.Throws<LatticeException>(() => master.Set("Blob").Get(1L));
                await Eventually.EndsAsync(write);
                await Eventually.EndsAsync(behind);
                var closing = Stopwatch.StartNew();
                await Eventually.EndsAsync(OwnThread.Run(() => master.CloseAsync()));
                Tell($"{store}: another master led after {taken.TotalSeconds:F1} s, Faulted after {faulted.TotalSeconds:F1} s, closed in {closing.Elapsed.TotalSeconds:F1} s");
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

    // Each run on the same master, which leads its store after it. One that is no proof (WhyNoProof) is told and done again, in
    // all as often as the row has runs, with another store when it left its master Faulted.
    private async Task RepeatAsync(string name, bool tls, TimeSpan away, Func<SilentPath, ILatticeDatabase, int, Task> absence)
    {
        await using var path = await SilentPath.OfAsync(encrypted, tls);
        var master = await OpenAsync(path.ConnectionString, name.ToLowerInvariant(), path);
        try
        {
            await PutAsync(master, 0, 1);
            var again = 0;
            for (var run = FirstSeed; run < FirstSeed + Runs; run++)
            {
                while (!await IsProofAsync(path, master, name, run, away, absence))
                {
                    again++;
                    Assert.True(again <= Runs, $"{name} is not complete: {again} runs were no proof.");
                    if (master.State != LatticeDatabaseStateEnum.Ready)
                    {
                        await master.DisposeAsync();
                        master = await OpenAsync(path.ConnectionString, $"{name}_{again}".ToLowerInvariant(), path);
                    }
                }
            }
        }
        finally
        {
            await master.DisposeAsync();
        }
    }

    // One run, told with its silences. Fails when the master did not hold what it promises, false when the run shows nothing.
    private static async Task<bool> IsProofAsync(
        SilentPath path, ILatticeDatabase master, string name, int run, TimeSpan away, Func<SilentPath, ILatticeDatabase, int, Task> absence)
    {
        var begin = path.Now;
        using var ended = new CancellationTokenSource();
        var watching = FaultedAsync(path, master, ended.Token);
        var told = await Record.ExceptionAsync(() => absence(path, master, run))
            ?? await Record.ExceptionAsync(() => PutAsync(master, -run, 1).WaitAsync(TestWait.Bound));
        var end = $"{master.State} after {(path.Now - begin).TotalSeconds:F1} s";
        await ended.CancelAsync();

        var isEarly = false;
        if (await watching is { } faulted)
        {
            var time = faulted - path.LastHeard(faulted).Question;
            isEarly = time < Promised - SeenLate;
            end = $"Faulted after {(faulted - begin).TotalSeconds:F1} s, {time.TotalSeconds:F1} s after the first question without an answer";
        }

        var silences = path.SilencesSince(begin);
        var noProof = isEarly ? null : WhyNoProof(path, silences, away);
        var isHeld = told is null && master.State == LatticeDatabaseStateEnum.Ready;
        var verdict = noProof ?? (isEarly ? "RED, Faulted too early" : isHeld ? "held" : "RED");
        Tell($"{name}, run {run}: {verdict}. {end}. Silent: {string.Join(", ", silences.Select(Describe))}");
        if (verdict != "held")
        {
            foreach (var line in path.HistorySince(begin))
            {
                Tell($"{name}, run {run} at {line}");
            }
        }

        Assert.True(noProof is not null || isHeld, $"Run {run} of {name}: the master is {master.State}. {told}");
        return noProof is null;
    }

    // Decided by what the path did and never by how the run ended, for a run that held as well; null for a run that counts.
    // The first thing that went another way than the row asks is told. OPEN is a case of its own, neither held nor set aside: the
    // path was back as long as the row says, the master got no confirmation, and so the silences add up for it.
    private static string? WhyNoProof(SilentPath path, IReadOnlyList<SilentPath.Silence> silences, TimeSpan away)
    {
        foreach (var silence in silences)
        {
            var silent = path.Between(silence.Answer, silence.Mend.Returned);
            if (silence.SinceQuestion > Longest || silence.SinceAnswer > LongestSinceAnswer)
            {
                return $"set aside, silent for too long {silent}";
            }

            // A timer may end a little early.
            if (silence.Mend.Started - silence.Answer < away - TimeSpan.FromSeconds(0.1))
            {
                return $"set aside, silent for too short a time {silent}";
            }

            if (silence.Next is { } next)
            {
                var back = path.Between(silence.Mend.Started, next.Returned);
                if (silence.Confirmed is null)
                {
                    return $"OPEN, no confirmation while the path was back {back}";
                }

                if (next.Returned - silence.Mend.Started > Back + TimeSpan.FromSeconds(1))
                {
                    return $"set aside, the path was back for too long {back}";
                }
            }
        }

        return null;
    }

    // The seconds since the last answer and since the first question without one, and what came of the time until the next cut.
    private static string Describe(SilentPath.Silence silence)
    {
        var silent = $"{silence.SinceAnswer.TotalSeconds:F1}/{silence.SinceQuestion.TotalSeconds:F1}";
        if (silence.Next is not { } next)
        {
            return silent;
        }

        var confirmed = silence.Confirmed is { } at ? $"confirmed at {(at - silence.Mend.Started).TotalSeconds:F1}" : "not confirmed";
        return $"{silent} (back {(next.Returned - silence.Mend.Started).TotalSeconds:F1}, {confirmed})";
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

        return path.Now;
    }

    // An absence begins at any moment between two checks of the leadership.
    private static Task UntilAnyMomentAsync(int run) => Task.Delay(new Random(run).NextDouble() * Defaults.LeadershipCheckInterval);

    private static void Tell(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static Task PutAsync(ILatticeDatabase master, long id, int bytes)
    {
        var blobs = master.Set("Blob");
        return blobs.UpsertAsync(Blobs.Blob(blobs, id, bytes)).AsTask();
    }

    private static async Task<ILatticeDatabase> OpenAsync(string connectionString, string store, SilentPath? watched = null)
    {
        ILatticePersistenceProvider provider = new LatticePostgreSqlProvider(connectionString, store);
        provider = watched?.Watch(provider) ?? provider;
        return await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = Blobs.Options(provider).Schema,
            CheckpointAge = TimeSpan.FromDays(1),
        });
    }
}
