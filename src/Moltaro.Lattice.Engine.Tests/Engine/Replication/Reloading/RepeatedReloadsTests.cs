using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Storage;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A child that has reloaded many times holds what one that has just opened holds: each load gives back everything it took.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class RepeatedReloadsTests
{
    // Not any number will do. With 9, 17 or 33 the last note makes a table grow in one of the two children, whose queue of
    // retired memory then keeps 216 bytes: they would differ, and rightly so.
    private const int Reloads = 20;

    // Of the test that counts handles: reloads before the first count, and the reloads and the number of the stretches after it.
    private const int WarmUp = 20;

    private const int Stretch = 40;

    private const int Stretches = 3;

    // Of the process that counts handles, for a hundred and forty reloads, on one slow processor too.
    private static readonly TimeSpan CountingBound = TimeSpan.FromMinutes(5);

    // The master writes a note during each load, so both children have loaded the same and applied changes after it. They
    // have one seed: under two of them, one child can need more overflow buckets for the same hashes than the other.
    [Fact]
    public async Task After_twenty_reloads_a_child_holds_exactly_what_a_child_that_has_just_opened_holds_and_nothing_of_its_earlier_loads()
    {
        var setup = new ReloadSetup { Allocator = new CountingNativeAllocator(), IndexSeed = IndexSeeds.Fixed };
        await using var nodes = await ReloadingNodes.OpenAsync(setup);
        var ended = new List<WeakReference>();
        for (var reload = 1; reload <= Reloads; reload++)
        {
            ended.AddRange(LoadProbe.Weak(nodes.Child));
            await nodes.LoseTooMuchAsync();
            await nodes.ReloadedAsync(reload);
        }

        var freshSetup = new ReloadSetup { Allocator = new CountingNativeAllocator(), IndexSeed = IndexSeeds.Fixed };
        await using var fresh = await nodes.OpenFreshAsync(freshSetup);
        await Eventually.AtAsync(fresh, nodes.Master.Position);
        await nodes.FollowsAsync();

        await Eventually.HoldsAsync(() => HeldBy(nodes.Child, setup) == HeldBy(fresh, freshSetup),
            () => $"After {Reloads} reloads the child holds {HeldBy(nodes.Child, setup)}, and a fresh one {HeldBy(fresh, freshSetup)}.");
        HeldInventory.ExpectAtRest(nodes.Child, (CountingNativeAllocator)setup.Allocator);
        Assert.Equal((0, 0), (nodes.ReadTime.LiveTimers, nodes.PositionTime.LiveTimers));
        ConnectionProbe.ExpectCollected(ended);
    }

    [Fact]
    public async Task Reloads_leave_no_handles() => await TestApplication.RunAloneAsync(
        $"{typeof(RepeatedReloadsTests).FullName}.{nameof(Reloads_leave_no_handles_in_a_process_where_nothing_else_runs)}", cases: 1, CountingBound);

    // What a reload leaves adds to every stretch. A thread that the pool comes to need has three handles and adds them to one,
    // so the stretch that added least is the one that tells: 3 at most without a leak, 34 at least with a handle left on purpose
    // by each reload, and 14 at least with one left by every second (Windows x64).
    [Fact(Explicit = true)]
    public async Task Reloads_leave_no_handles_in_a_process_where_nothing_else_runs()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var counts = new List<int> { await ReloadAndCountAsync(WarmUp) };
        for (var stretch = 0; stretch < Stretches; stretch++)
        {
            counts.Add(await ReloadAndCountAsync(Stretch));
        }

        var least = counts.Zip(counts.Skip(1), (before, after) => after - before).Min();
        Assert.True(least < Stretch / 4, $"Each {Stretch} reloads left {least} handles or more: the process has {counts[0]} after {WarmUp} reloads, and then {string.Join(", ", counts.Skip(1))}.");

        async Task<int> ReloadAndCountAsync(int reloads)
        {
            var done = nodes.StepsAt(Child.Following.ReloadStepEnum.Published);
            for (var reload = 1; reload <= reloads; reload++)
            {
                await nodes.LoseTooMuchAsync();
                await nodes.ReloadedAsync(done + reload);
            }

            return HandlesAtRest.Count();
        }
    }

    private static Held HeldBy(EngineDatabase child, ReloadSetup setup) =>
        new(child.Budget.Charged, ((CountingNativeAllocator)setup.Allocator!).OutstandingBytes, setup.Time.LiveTimers);

    private readonly record struct Held(long Charged, long Native, int Timers);
}
