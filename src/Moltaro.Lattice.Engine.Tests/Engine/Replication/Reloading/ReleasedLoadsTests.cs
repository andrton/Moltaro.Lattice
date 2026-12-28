using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.ReloadSchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// Nothing keeps a load alive that has ended, or the failure that ended it.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class ReleasedLoadsTests
{
    // Its arrays, its connection and what was made for them, which only the collector frees.
    [Fact]
    public async Task Nothing_managed_of_the_old_load_is_held_while_the_new_one_loads()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var ended = LoadProbe.WithoutItsTables(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);

        // Sooner than the hold ends by its own bound.
        ConnectionProbe.ExpectCollected(ended, Bound / 2);

        held.Release();
        await nodes.ReloadedAsync();
    }

    // An application may drop an enumerator without a Dispose, or keep it for as long as it runs.
    [Fact]
    public async Task What_an_application_keeps_of_the_time_before_a_reload_keeps_nothing_of_the_old_load_alive()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var kept = Keep(nodes.Child);
        var load = LoadProbe.Weak(nodes.Child);

        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync();

        ConnectionProbe.ExpectCollected(load);
        GC.KeepAlive(kept);
    }

    // Each attempt has a clock, and the one before leads to it. A child tries for as long as its loads fail.
    [Fact]
    public async Task A_child_whose_loads_fail_keeps_the_clock_of_the_last_one_only()
    {
        await using var loads = await FailingLoads.OpenAsync(LoadFailureEnum.DefectOfTheChild);
        var child = loads.Nodes.Child;
        loads.Mend();
        await loads.Nodes.ReloadedAsync();
        var kept = Keep(child);
        var lockHandle = await child.Locks.TryAcquireExclusiveAsync("kept", Bound);
        Assert.NotNull(lockHandle);

        var clocks = new ConcurrentQueue<WeakReference>([WeakClock(child)]);
        loads.Fail(() =>
        {
            clocks.Enqueue(WeakClock(child));
            return new InvalidOperationException("A defect of the child.");
        });
        await loads.Nodes.LoseTooMuchAsync();
        await loads.Nodes.UntilAsync(() => clocks.Count > 6, () => $"The child does not go on trying: {loads.Nodes.Describe()}.");

        ConnectionProbe.ExpectCollected([.. clocks.Take(6)], Bound / 2);
        GC.KeepAlive(kept);
        GC.KeepAlive(lockHandle);
    }

    // It comes from the middle of the load, and what it refers to is not known here.
    [Fact]
    public async Task What_ended_a_load_that_failed_is_not_held_once_the_child_is_Ready()
    {
        await using var loads = await FailingLoads.OpenAsync(LoadFailureEnum.DefectOfTheChild);
        var failure = await WeakRefusalAsync(loads);

        loads.Mend();
        await loads.Nodes.ReloadedAsync();

        ConnectionProbe.ExpectCollected([failure]);
    }

    // No strong reference leaves the method.
    private static async Task<WeakReference> WeakRefusalAsync(FailingLoads loads) =>
        new(Assert.IsType<InvalidOperationException>(await loads.RefusalAsync()));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference WeakClock(EngineDatabase child) => new(child.Clock);

    // Every object an application can hold, the enumerators each after its first step.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<object> Keep(EngineDatabase child)
    {
        var reads = new EntryReads(child);
        var batch = child.CreateWriteBatch();
        batch.Insert(new Note { Id = 2 });
        var kept = new List<object> { reads, batch, child.Schema, child.Set<Note>().CreateUpdate(1L), child.Set<Entry>().Enumerate() };
        foreach (var kind in EntryReads.LazyKinds)
        {
            var steps = reads.Start(kind);
            Assert.True(steps.MoveNext());
            kept.Add(steps);
        }

        return kept;
    }
}
