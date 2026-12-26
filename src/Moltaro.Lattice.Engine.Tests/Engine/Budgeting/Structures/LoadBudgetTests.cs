using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Structures;

// The budget of one load of a child, which is a part of the budget of its instance: the limit of the instance decides, and
// the end of the load gives back everything it took, whatever its structures gave back themselves
// (docs/design/storage-and-maintenance.md, "The memory budget").
public sealed class LoadBudgetTests
{
    private const long Limit = 1024 * 1024;

    [Fact]
    public void A_charge_of_a_load_is_one_of_its_instance_and_the_limit_of_the_instance_decides()
    {
        var instance = new MemoryBudget(Limit);
        instance.Reserve(1_000);
        var load = instance.ForLoad();
        Assert.Equal(Limit, load.Limit);

        var array = load.Allocate<byte>(100);
        load.Reserve(5_000);
        load.ReserveHeadroom(2_000, deleteReserve: 0);
        var held = 7_000 + MemoryBudget.ArrayBytes<byte>(100);
        Assert.Equal((held, 1_000 + held), (load.Charged, instance.Charged));
        Assert.Equal((2_000, 0), (load.Headroom, instance.Headroom));

        Assert.False(load.TryReserve(Limit - instance.Charged + 1));
        Assert.Throws<BudgetRefusedException>(() => load.Reserve(Limit));
        Assert.Equal((held, 1_000 + held), (load.Charged, instance.Charged));

        load.Release(array);
        load.Release(5_000);
        Assert.Equal((2_000, 3_000), (load.Charged, instance.Charged));
        Assert.True(load.TryReserve(Limit - instance.Charged));
        Assert.Equal(Limit, instance.Charged);
    }

    [Fact]
    public void The_end_of_a_load_gives_back_all_it_took_and_nothing_that_comes_later_changes_the_charge()
    {
        var instance = new MemoryBudget(Limit);
        instance.Reserve(1_000);
        var ended = instance.ForLoad();
        ended.Reserve(5_000);
        ended.ReserveHeadroom(2_000, deleteReserve: 0);
        ended.Release(500);

        ended.Close();
        Assert.Equal((0, 1_000), (ended.Charged, instance.Charged));

        var next = instance.ForLoad();
        next.Reserve(3_000);
        ended.Release(4_500);
        ended.Close();
        Assert.False(ended.TryReserve(1));
        Assert.Equal((3_000, 4_000), (next.Charged, instance.Charged));
    }

    // Each reservation and each release is either of the load that ends, and goes with it, or changes nothing.
    [Fact]
    public async Task Charges_that_race_the_end_of_a_load_leave_nothing_behind()
    {
        var instance = new MemoryBudget(Limit);
        var loads = Enumerable.Range(0, 200).Select(_ => instance.ForLoad()).ToArray();
        using var next = new Barrier(3);
        var charging = Enumerable.Range(0, 2).Select(_ => OwnThread.Run(() =>
        {
            foreach (var load in loads)
            {
                next.SignalAndWait(Bound);
                for (var charge = 0; charge < 50 && load.TryReserve(7); charge++)
                {
                    load.Release(charge % 2 == 0 ? 7 : 0);
                }
            }

            return true;
        })).ToArray();

        foreach (var load in loads)
        {
            Assert.True(next.SignalAndWait(Bound));
            load.Close();
        }

        await Task.WhenAll(charging).WaitAsync(Bound);
        Assert.All(loads, load => Assert.Equal(0, load.Charged));
        Assert.Equal(0, instance.Charged);
    }

    // The wait for memory is one of the instance, whoever gives the memory back.
    [Theory]
    [InlineData("release")]
    [InlineData("reusable")]
    [InlineData("end")]
    public async Task Memory_a_load_gives_back_wakes_the_waiter_of_the_instance(string by)
    {
        var instance = new MemoryBudget(Limit);
        var load = instance.ForLoad();
        load.Reserve(1_000);
        var ticket = instance.BeginRetry();
        instance.EndRetry();
        var freed = instance.WhenFreedAfter(ticket);
        Assert.False(freed.IsCompleted);

        switch (by)
        {
            case "release":
                load.Release(1);
                break;
            case "reusable":
                load.NoteReusable();
                break;
            default:
                load.Close();
                break;
        }

        await freed.WaitAsync(Bound);
        instance.EndWait();
    }

    // The arrays that wait for the reads are those of one load, and go with it.
    [Fact]
    public void The_arrays_a_load_releases_after_the_reads_are_its_own()
    {
        var instance = new MemoryBudget(Limit);
        var load = instance.ForLoad();
        var replaced = load.Allocate<long>(10);
        load.ReserveAfterReads(1);
        load.ReleaseAfterReads(replaced);
        Assert.Equal((true, false), (load.HasAfterReads, instance.HasAfterReads));

        load.Close();
        Assert.Equal(0, instance.Charged);
    }

    [Fact]
    public void A_load_of_a_closed_instance_is_refused_and_its_end_changes_nothing()
    {
        var instance = new MemoryBudget(Limit);
        var load = instance.ForLoad();
        load.Reserve(1_000);
        instance.Close();

        Assert.False(load.TryReserve(1));
        load.Release(500);
        load.Close();
        Assert.Equal((0, 0), (load.Charged, instance.Charged));
    }
}
