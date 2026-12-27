using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Probes against "a call that is late by whole reloads never reaches a load that has ended, and a write is told what became
// of it". Calls of every kind stop inside the child, or have begun, in one load, and go on at any step of any later reload.
// The seed gives the calls, the reloads and the steps.
public sealed class SuspendedOverReloadsProbes(ITestOutputHelper output)
{
    private const long FirstNote = 1_000_000;

    // Raised by hand for a long run.
    private static readonly int Runs = Number("LATTICE_BREAKER_RUNS", 8);

    private static readonly int Reloads = Number("LATTICE_BREAKER_RELOADS", 3);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

    private static readonly ReloadMomentEnum[] Moments =
    [
        ReloadMomentEnum.Asking, ReloadMomentEnum.Answered, ReloadMomentEnum.Accepted, ReloadMomentEnum.Marked, ReloadMomentEnum.Swept, ReloadMomentEnum.Freed,
        ReloadMomentEnum.Loading, ReloadMomentEnum.CatchingUp, ReloadMomentEnum.CaughtUp, ReloadMomentEnum.Published,
    ];

    public static TheoryData<int> Seeds => [.. Enumerable.Range(FirstSeed, Runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Calls_that_stop_in_one_load_and_go_on_at_a_step_of_a_later_reload_find_a_later_load_whole_or_end(int seed)
    {
        var random = new Random(seed);
        var memory = new CountingNativeAllocator();
        var stops = new WritesThatStop();
        var writes = new List<LateWrite>();
        var submitted = new List<LateWrite>();
        var log = new List<string>();
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup
        {
            Allocator = memory,
            OperationSubmitting = _ => stops.Hold(WriteStopEnum.Submitting),
            BeforeWriteAdmission = (_, _) => stops.Hold(WriteStopEnum.Admitting),
        });
        var reads = new EntryReads(nodes.Child);
        var late = new List<LateReads>();
        var masters = new List<EngineDatabase> { nodes.Master };
        var begun = new List<(string Kind, long Round, IEnumerator<object> Steps)>();
        try
        {
            var reloads = 1 + random.Next(Reloads);
            for (var reload = 1; reload <= reloads; reload++)
            {
                var kinds = EntryReads.Kinds.Where(_ => random.Next(4) == 0).ToList();
                late.Add(new LateReads(await SuspendedReads.StartAsync(nodes.Child, reads, kinds)));
                var kind = EntryReads.LazyKinds.ElementAt(random.Next(EntryReads.LazyKinds.Count()));
                var steps = reads.Start(kind);
                Assert.True(steps.MoveNext());
                Assert.Equal(nodes.Round, ReloadSchema.RoundOf(steps.Current));
                begun.Add((kind, nodes.Round, steps));
                foreach (var stop in Enum.GetValues<WriteStopEnum>())
                {
                    var held = stops.Next(stop);
                    var note = FirstNote + writes.Count;
                    var write = Task.Run(() => ReloadSchema.WriteNoteAsync(nodes.Child, note));
                    await held.ReachedAsync(write);
                    writes.Add(new LateWrite(note, held, write));
                }

                var moments = Moments.OrderBy(_ => random.Next()).Take(1 + random.Next(3)).Order().ToList();
                var holds = moments.Select(nodes.HoldAt).ToList();
                if (random.Next(3) == 0)
                {
                    var next = await nodes.OpenMasterAsync(nodes.Round + 1);
                    nodes.TakeOver(next, nodes.Round + 1);
                    nodes.Link.Refusing = false;
                    masters.Add(next);
                    log.Add("another master");
                }
                else
                {
                    await nodes.LoseTooMuchAsync();
                }

                foreach (var (moment, hold) in moments.Zip(holds))
                {
                    await nodes.ReachedAsync(moment, hold);
                    var isLoading = moment >= ReloadMomentEnum.Marked;
                    await GoOnAsync($"{reload}: {moment}", isLoading ? nodes.Round : nodes.Round - 1, isLoading);
                    hold.Release();
                }

                await nodes.ReloadedAsync(reload);
                await GoOnAsync($"{reload}: back", nodes.Round, isLoading: false);

                // They end before the next ones stop, which would meet them where they are to stop alone, and the change of a
                // write passes before the link holds one for the next reload.
                foreach (var group in late.Where(group => group.IsReleased))
                {
                    await group.ExpectAsync(nodes.Round);
                }

                await Task.WhenAny(Task.WhenAll(submitted.Select(write => write.Task)), Task.Delay(Bound));
                await nodes.FollowsAsync();
            }

            foreach (var group in late)
            {
                group.Release(nodes.Round);
                await group.ExpectAsync(nodes.Round);
            }

            writes.ForEach(write => write.Held.Release());
            log.Add(await ExpectWritesAsync(nodes, masters, writes));
            foreach (var (kind, round, steps) in begun.Where(read => read.Round < nodes.Round))
            {
                await EntryReads.ExpectEndedAsync($"{kind}, begun in round {round}", steps);
            }

            await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);
            memory.ExpectEverythingReturned();
        }
        finally
        {
            output.WriteLine($"seed {seed}: {string.Join("; ", log)}; {nodes.Describe()}");
            stops.Release();
            late.ForEach(group => group.Dispose());
        }

        // Some of what has stopped goes on now, and some reads and one write begin.
        async Task GoOnAsync(string moment, long earliest, bool isLoading)
        {
            var released = late.Where(group => !group.IsReleased && random.Next(3) == 0).ToList();
            released.ForEach(group => group.Release(earliest));
            var going = writes.Where(write => !submitted.Contains(write) && random.Next(3) == 0).ToList();
            going.ForEach(write => write.Held.Release());
            submitted.AddRange(going);
            log.Add($"{moment} {released.Sum(group => group.Count)} reads, {going.Count} writes");
            foreach (var (kind, round, steps) in begun.Where(read => isLoading && random.Next(3) == 0))
            {
                await EntryReads.ExpectEndedAsync($"{kind}, begun in round {round}", steps);
            }

            if (isLoading)
            {
                var kind = EntryReads.Kinds.ElementAt(random.Next(EntryReads.Kinds.Count()));
                var waiting = reads.Begin(kind);
                await nodes.WaitingAsync([waiting]);
                late.Add(new LateReads(kind, waiting, nodes.Round));
                foreach (var group in released)
                {
                    group.ExpectNoneOfBefore(nodes.Round);
                }
            }
        }
    }

    // A write that ended with a result is there in the history of its position and nowhere else, one that was refused nowhere.
    private static async Task<string> ExpectWritesAsync(ReloadingNodes nodes, List<EngineDatabase> masters, List<LateWrite> writes)
    {
        await Task.WhenAny(Task.WhenAll(writes.Select(write => write.Task)), Task.Delay(Bound));
        await nodes.FollowsAsync();
        Assert.Equal(await ReloadSchema.NotesOfAsync(nodes.Master), await ReloadSchema.NotesOfAsync(nodes.Child));
        var notes = new Dictionary<ulong, long[]>();
        foreach (var master in masters)
        {
            notes.Add(master.Position.History, await ReloadSchema.NotesOfAsync(master));
        }

        foreach (var (note, _, write) in writes)
        {
            Assert.True(write.IsCompleted, $"The write {note} has not ended.");
            ulong[] there = [.. notes.Where(history => history.Value.Contains(note)).Select(history => history.Key)];
            if (write.IsCompletedSuccessfully)
            {
                Assert.Equal([write.Result.Position.History], there);
                continue;
            }

            var error = Assert.IsType<LatticeException>(write.Exception!.InnerException).Error;
            Assert.True(error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.HistoryMismatch or LatticeErrorEnum.IndeterminateOutcome, $"The write {note} ended with {error}.");
            Assert.True(there.Length == 0 || (there.Length == 1 && error == LatticeErrorEnum.IndeterminateOutcome), $"The write {note} ended with {error} and ran in {there.Length} histories.");
        }

        return $"{writes.Count(write => write.Task.IsCompletedSuccessfully)} of {writes.Count} writes ran";
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;

    private sealed record LateWrite(long Note, HeldEngineCallback Held, Task<LatticeWriteResult> Task);
}
