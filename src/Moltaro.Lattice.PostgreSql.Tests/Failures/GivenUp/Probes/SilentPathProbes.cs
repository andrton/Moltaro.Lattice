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

    public static bool LaneEnabled => Runs > 0;

    [Theory(Skip = "Started by hand; LATTICE_SILENT_RUNS says how often.", SkipUnless = nameof(LaneEnabled))]
    [InlineData(Small, false)]
    [InlineData(Small, true)]
    [InlineData(Large, false)]
    [InlineData(Large, true)]
    public Task A_master_that_writes_rides_out_a_path_that_is_silent_for_the_whole_recovery_wait(int bytes, bool tls) =>
        RepeatAsync($"rides_{bytes}_{tls}", tls, async (path, master, run) =>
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
        RepeatAsync($"idle_{tls}", tls, async (path, _, run) =>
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
        return RepeatAsync(store, tls, async (path, master, run) =>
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
        RepeatAsync($"back_{tls}", tls, async (path, master, run) =>
        {
            await path.CutAsync();
            var write = PutAsync(master, run, Small);
            for (var absence = 0; absence < 5; absence++)
            {
                await Task.Delay(TimeSpan.FromSeconds(28));
                await path.MendAsync();
                await Task.Delay(TimeSpan.FromSeconds(3));
                Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
                await path.CutAsync();
            }

            await path.MendAsync();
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
                await path.CutAsync();
                var watch = Stopwatch.StartNew();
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

    // Each run on the same master, which leads its store after it.
    private async Task RepeatAsync(string name, bool tls, Func<SilentPath, ILatticeDatabase, int, Task> absence)
    {
        await using var path = await SilentPath.OfAsync(encrypted, tls);
        await using var master = await OpenAsync(path.ConnectionString, name.ToLowerInvariant());
        await PutAsync(master, 0, 1);
        for (var run = FirstSeed; run < FirstSeed + Runs; run++)
        {
            var watch = Stopwatch.StartNew();
            var told = await Record.ExceptionAsync(() => absence(path, master, run));
            var after = await Record.ExceptionAsync(() => PutAsync(master, -run, 1).WaitAsync(TestWait.Bound));
            Tell($"{name}, run {run}: {master.State} after {watch.Elapsed.TotalSeconds:F1} s");
            Assert.True(told is null && after is null && master.State == LatticeDatabaseStateEnum.Ready,
                $"Run {run} of {name}: the master is {master.State}. {told ?? after}");
        }
    }

    // An absence begins at any moment between two checks of the leadership.
    private static Task UntilAnyMomentAsync(int run) => Task.Delay(new Random(run).NextDouble() * Defaults.LeadershipCheckInterval);

    private static void Tell(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static Task PutAsync(ILatticeDatabase master, long id, int bytes)
    {
        var blobs = master.Set("Blob");
        return blobs.UpsertAsync(Blobs.Blob(blobs, id, bytes)).AsTask();
    }

    private static async Task<ILatticeDatabase> OpenAsync(string connectionString, string store)
    {
        var provider = new LatticePostgreSqlProvider(connectionString, store);
        return await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = Blobs.Options(provider).Schema,
            CheckpointAge = TimeSpan.FromDays(1),
        });
    }
}
