using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.Breaker;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Probes against "a read returns the data of one load, never of one before it" and "a write submitted once runs once at
// most, and a refused one does not run", on children whose connections fail at any byte and whose master keeps next to
// nothing for them, so that nearly every loss is a load, while every node writes and every child is read without a pause.
// A seed gives the failures and the writes; the threads decide how they meet, so a run that passes has seen many meetings
// and not every one.
public sealed class ReloadsUnderWritesProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Runs = LongRun.Number("LATTICE_BREAKER_RUNS", 1);

    private static readonly int Seconds = LongRun.Number("LATTICE_BREAKER_SECONDS", 2);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_BREAKER_SEED", 1);

    // Of the master, for a child that follows, where a load stops for longer.
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(100);

    public static TheoryData<int> Seeds => [.. Enumerable.Range(FirstSeed, Runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public Task Reads_go_forward_and_every_write_runs_as_its_caller_was_told_while_every_loss_is_a_load(int seed) =>
        RunAsync(seed, damages: false, memoryFails: false);

    // Some loads end by a wrong byte and some by the memory of the child, but never two of a reload by its memory.
    [Theory]
    [MemberData(nameof(Seeds))]
    public Task The_same_holds_when_loads_fail_for_every_other_cause_as_well(int seed) =>
        RunAsync(unchecked(seed + 500_000), damages: true, memoryFails: true);

    // The master keeps enough for some of these loads to become Ready, and gives the others up in their build.
    [Theory]
    [MemberData(nameof(Seeds))]
    public Task The_same_holds_when_loads_stop_for_longer_than_the_master_waits_for_a_child_that_follows(int seed) =>
        RunAsync(unchecked(seed + 900_000), damages: true, memoryFails: false, stops: true);

    private async Task RunAsync(int seed, bool damages, bool memoryFails, bool stops = false)
    {
        var steps = new int[(int)ReloadStepEnum.Refused + 1];
        var memories = new List<FailingMemory>();
        var pauses = new List<LoadPauses>();
        await using var world = new WritesOverLosses(seed, keptForAChild: stops ? 1 << new Random(seed).Next(12, 17) : 1)
        {
            Damages = damages,
            SlowPeerTimeout = stops ? ShortTimeout : new LatticeDatabaseOptions().SlowPeerTimeout,
            CreateChild = (number, options) =>
            {
                var memory = new FailingMemory(new Random(HashCode.Combine(seed, number)), memoryFails ? 4 : 0);
                memories.Add(memory);
                var pause = stops ? new LoadPauses(new Random(HashCode.Combine(seed, number, 2)), 2 * ShortTimeout) : null;
                if (pause is not null)
                {
                    pauses.Add(pause);
                }

                return EngineDatabase.Create(options, new EngineTestInputs
                {
                    Allocator = memory,
                    AtReloadStep = step =>
                    {
                        Interlocked.Increment(ref steps[(int)step]);
                        memory.Reach(step);
                        pause?.Reach(step);
                    },
                    BeforeChildPreparationMember = _ => pause?.Step(),
                    BeforeChildSendAdmission = _ => pause?.Step(),
                    BeforeChildFollowing = pause is null ? null : pause.BeforeFollowing,
                });
            },
        };
        await world.StartAsync();
        memories.ForEach(memory => memory.Start());
        var readers = world.Nodes.Select(child => new ReadersOverReloads(child, WritesOverLosses.Keys)).ToList();
        var reading = readers.SelectMany((reader, place) => new[]
        {
            OwnThread.Run(() => reader.Run(new Random(HashCode.Combine(seed, place, 1)))),
            OwnThread.Run(() => reader.Run(new Random(HashCode.Combine(seed, place, 2)))),
            OwnThread.Run(reader.Watch),
        }).ToList();
        try
        {
            // The loads the run is for come sooner or later: how many fall into its time is a matter of the machine.
            var seen = Eventually.HoldsAsync(() => Missing() is null, () => $"{Missing()} {world.Describe()}", 2 * TestWait.Bound);
            await world.RunAsync(Task.WhenAll(Task.Delay(TimeSpan.FromSeconds(Seconds)), seen));
            memories.ForEach(memory => memory.Stop());
            await world.ExpectAsync();
        }
        finally
        {
            memories.ForEach(memory => memory.Stop());
            readers.ForEach(reader => reader.Stop());
            output.WriteLine($"{world.Describe()}; {steps[(int)ReloadStepEnum.Marked]} loads ended, {steps[(int)ReloadStepEnum.Published]} came, {steps[(int)ReloadStepEnum.Refused]} were refused memory, {pauses.Sum(pause => pause.Count)} times one stopped; {string.Join("; ", readers.Select(reader => reader.Describe()))}.");
        }

        await BoundedWait.ForAsync(Task.WhenAll(reading), "The reads of the children");
        foreach (var child in world.Nodes)
        {
            await child.CloseAsync().AsTask().WaitAsync(TestWait.Bound);
        }

        Assert.All(memories, memory => Assert.Equal(0, memory.Outstanding));

        // What the run is for and has not met yet.
        string? Missing()
        {
            if (Volatile.Read(ref steps[(int)ReloadStepEnum.Published]) == 0)
            {
                return "No child has loaded again.";
            }

            if (stops && pauses.Sum(pause => pause.Count) == 0)
            {
                return "No load stopped.";
            }

            return memoryFails && Volatile.Read(ref steps[(int)ReloadStepEnum.Refused]) == 0 ? "No load was refused memory." : null;
        }
    }
}
