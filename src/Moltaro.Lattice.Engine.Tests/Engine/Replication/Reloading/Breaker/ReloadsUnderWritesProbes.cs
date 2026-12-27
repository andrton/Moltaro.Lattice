using Moltaro.Lattice.Engine.Child.Following;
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
    private static readonly int Runs = Number("LATTICE_BREAKER_RUNS", 1);

    private static readonly int Seconds = Number("LATTICE_BREAKER_SECONDS", 2);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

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

    private async Task RunAsync(int seed, bool damages, bool memoryFails)
    {
        var steps = new int[7];
        var memories = new List<FailingMemory>();
        await using var world = new WritesOverLosses(seed, keptForAChild: 1)
        {
            Damages = damages,
            CreateChild = (number, options) =>
            {
                var memory = new FailingMemory(new Random(HashCode.Combine(seed, number)), memoryFails ? 4 : 0);
                memories.Add(memory);
                return EngineDatabase.Create(options, new EngineTestInputs
                {
                    Allocator = memory,
                    AtReloadStep = step =>
                    {
                        Interlocked.Increment(ref steps[(int)step]);
                        memory.Reach(step);
                    },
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
            await world.RunAsync(TimeSpan.FromSeconds(Seconds));
            memories.ForEach(memory => memory.Stop());
            await world.ExpectAsync();
        }
        finally
        {
            memories.ForEach(memory => memory.Stop());
            readers.ForEach(reader => reader.Stop());
            output.WriteLine($"{world.Describe()}; {steps[(int)ReloadStepEnum.Marked]} loads ended, {steps[(int)ReloadStepEnum.Published]} came, {steps[(int)ReloadStepEnum.Refused]} were refused memory; {string.Join("; ", readers.Select(reader => reader.Describe()))}.");
        }

        await BoundedWait.ForAsync(Task.WhenAll(reading), "The reads of the children");
        Assert.True(steps[(int)ReloadStepEnum.Published] > 0, "No child has loaded again.");
        Assert.True(!memoryFails || steps[(int)ReloadStepEnum.Refused] > 0, "No load was refused memory.");
        foreach (var child in world.Nodes)
        {
            await child.CloseAsync().AsTask().WaitAsync(TestWait.Bound);
        }

        Assert.All(memories, memory => Assert.Equal(0, memory.Outstanding));
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;
}
