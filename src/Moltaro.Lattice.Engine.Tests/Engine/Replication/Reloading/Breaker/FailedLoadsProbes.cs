using System.Diagnostics;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Probes against "a load that failed leaves nothing behind", over hundreds of them that fail by a defect of the child, a wrong
// byte or a lost connection, while the application keeps what it began before the first of them. The defect comes at the
// beginning of the loads, or after the build, when the child already gives signs of life.
public sealed class FailedLoadsProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Loads = LongRun.Number("LATTICE_BREAKER_LOADS", 80);

    private static readonly int Seed = LongRun.Number("LATTICE_BREAKER_SEED", 1);

    private const int WarmUp = 30;

    private const long TheNote = 1;

    [Fact]
    public async Task Hundreds_of_loads_that_failed_leave_nothing_in_the_child_or_in_its_master() => output.WriteLine(await TestApplication.RunAloneAsync(
        $"{typeof(FailedLoadsProbes).FullName}.{nameof(Hundreds_of_loads_that_failed_leave_nothing_in_a_process_where_nothing_else_runs)}", cases: 2, TimeSpan.FromMinutes(10 + (Loads / 100))));

    [Theory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hundreds_of_loads_that_failed_leave_nothing_in_a_process_where_nothing_else_runs(bool afterTheBuild)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = ReloadSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            PendingDeliveryByteLimit = 1,
            SlowPeerTimeout = TimeSpan.FromSeconds(1),
        }, new EngineTestInputs { IndexSeed = IndexSeeds.Fixed });
        await ReloadSchema.WriteRoundAsync(master, 1);
        await WriteAsync(master);
        var memory = new FailingRequests(new Random(Seed), afterTheBuild);
        await using var link = FailingLink.Start(master.ListenUri!, Seed, TimeSpan.FromMilliseconds(30), damages: true);
        await using var child = await ReplicationNodes.OpenChildAsync(
            Returning.ChildOptions(link.Address, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2)),
            new EngineTestInputs
            {
                Allocator = memory,
                AtReloadStep = memory.Reach,
                IndexSeed = IndexSeeds.Fixed,
                Arena = new ArenaOptions { MemoryLimit = 64 * 1024 * 1024, SegmentSize = 64 * 1024 },
            });
        var kept = Keep(child);
        var ahead = child.WaitForPositionAsync(Returning.Ahead(child.Position, 1_000_000), ReplicationNodes.BeyondTheBound).AsTask();

        var few = await FailAsync(WarmUp);
        var many = await FailAsync(Loads);

        output.WriteLine($"Seed {Seed}: {memory.Failures} loads failed by a defect {(afterTheBuild ? "after the build" : "at their beginning")}, {link.Connections} connections; after the first {WarmUp} {few}, and after {Loads} more {many}.");
        Assert.Equal((few.Native, few.Child, few.Master), (many.Native, many.Child, many.Master));

        // The runtime makes and drops some of its own, and what a load leaves is there for each of them: 80 loads added 11 handles
        // at most, and 84 at least where each left one on purpose (Windows x64).
        Assert.True(many.Timers - few.Timers < Loads / 2, $"{Loads} loads that failed left {many.Timers - few.Timers} timers.");
        Assert.True(many.Handles - few.Handles < Loads / 2, $"{Loads} loads that failed left {many.Handles - few.Handles} handles.");
        ExpectAsMany(few.Trying, many.Trying, "in a child that still tries");
        ExpectAsMany(few.Objects, many.Objects, "in a child that is Ready again");
        Assert.False(ahead.IsCompleted);
        GC.KeepAlive(kept);

        // The child is Ready again after it.
        async Task<Held> FailAsync(int loads)
        {
            var until = memory.Failures + loads;
            memory.Start();
            for (var (waited, turn) = (Stopwatch.StartNew(), 0); memory.Failures < until; await Task.Delay(2), turn++)
            {
                Assert.True(waited.Elapsed < Bound + TimeSpan.FromMilliseconds(100 * loads), $"{memory.Failures} loads failed, not {until}: {Returning.Describe(child)}.");

                // A child that lost nothing needs no load. Every write leaves the receipt of its operation at the master.
                if (child.State == LatticeDatabaseStateEnum.Ready)
                {
                    await WriteAsync(master);
                }

                // One load in some fails by its connection.
                if (turn % 5 == 0)
                {
                    link.Fail();
                }
                else
                {
                    link.Mend();
                }
            }

            using var holding = memory.HoldNextFailure();
            await holding.ReachedAsync();
            var trying = ReachableObjects.CountFrom(child, master, ahead, kept);
            memory.Stop();
            link.Mend();
            holding.Release();
            await Returning.FollowsAtAsync(child, master.Position);
            await new EntryReads(child).ExpectRoundAsync(1);
            await Eventually.HoldsAsync(() => ConnectionProbe.Count(master) == 1 && KeptFor(master) == 1,
                () => $"The master runs {ConnectionProbe.Count(master)} connections and keeps {KeptFor(master)} places for the one child.");
            var handles = HandlesAtRest.Count();
            return new Held(trying, ReachableObjects.CountFrom(child, master, ahead, kept), Timer.ActiveCount, handles, memory.Outstanding, child.Budget.Charged, master.Budget.Charged);
        }
    }

    private static void ExpectAsMany(Dictionary<Type, int> few, Dictionary<Type, int> many, string where)
    {
        var left = many.Select(type => (type.Key, Left: type.Value - few.GetValueOrDefault(type.Key))).Where(type => type.Left >= Loads / 2).ToList();
        Assert.True(left.Count == 0, $"{Loads} loads that failed left {string.Join(", ", left.Select(type => $"{type.Left} {type.Key}"))} {where}.");
    }

    // The same note each time, so that the master holds no more than before.
    private static async Task WriteAsync(EngineDatabase master) =>
        await master.Set<ReloadSchema.Note>().UpsertAsync(new ReloadSchema.Note { Id = TheNote, Text = "note" });

    // What an application can hold of the first load, the passes each after its first step.
    private static List<object> Keep(EngineDatabase child)
    {
        var reads = new EntryReads(child);
        var kept = new List<object> { child.CreateWriteBatch(), child.Set<ReloadSchema.Note>().CreateUpdate(TheNote), child.Set<ReloadSchema.Entry>().Enumerate() };
        foreach (var kind in EntryReads.LazyKinds)
        {
            var steps = reads.Start(kind);
            Assert.True(steps.MoveNext());
            kept.Add(steps);
        }

        return kept;
    }

    // The children it sends to, and those that are away and may come back.
    private static int KeptFor(EngineDatabase master)
    {
        var kept = -1;
        _ = master.TryRunMaintenanceStep(parts => kept = parts.Delivery.CursorCount + parts.Delivery.ClaimCount);
        return kept;
    }

    // What can be reached from both nodes and from what the application keeps, while the child tries and once it is Ready, and
    // what the process has.
    private sealed record Held(Dictionary<Type, int> Trying, Dictionary<Type, int> Objects, long Timers, int Handles, int Native, long Child, long Master)
    {
        public override string ToString() => $"{Trying.Values.Sum()} objects in a load and {Objects.Values.Sum()} after it, {Timers} timers, {Handles} handles, {Native} segments, {Child} and {Master} bytes charged";
    }
}
