using Moltaro.Lattice.Engine.Lifecycle;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;

// A read that waits for a reload is refused only while one goes on (ReloadWaits). The child says that it is Ready before it
// wakes its reads, and the time of a read can be up between the two, where no instance can be held.
public sealed class ReloadWaitsTests
{
    private static readonly TimeSpan ReloadReadTimeout = TimeSpan.FromSeconds(1);

    private readonly ControlledTime _time = new();

    private readonly InstanceLifecycle _lifecycle;

    private readonly ReloadWaits _waits;

    public ReloadWaitsTests()
    {
        _lifecycle = ReadyLifecycle.Of(this);
        _waits = new ReloadWaits(_lifecycle, ReloadReadTimeout, _time, () => null);
    }

    [Fact]
    public async Task A_read_whose_time_is_up_once_the_child_is_Ready_goes_on_though_nothing_has_woken_it()
    {
        BeginReload();
        using var looking = new HeldEngineCallback();
        var read = await BeginWhenTheTimeIsUpAsync(looking);

        _lifecycle.Enter(LatticeDatabaseStateEnum.Ready);
        looking.Release();

        await read.WaitAsync(Bound);
    }

    // It has the whole time of the second reload, as every read of that one.
    [Fact]
    public async Task A_read_whose_time_is_up_as_the_next_reload_begins_waits_for_that_one()
    {
        BeginReload();
        using var looking = new HeldEngineCallback();
        var read = await BeginWhenTheTimeIsUpAsync(looking);

        _lifecycle.Enter(LatticeDatabaseStateEnum.Ready);
        BeginReload();
        var looks = _time.LookCount;
        looking.Release();
        await Eventually.HoldsAsync(() => _time.LookCount > looks || read.IsCompleted, "The read did not look at the clock again.");
        Assert.False(read.IsCompleted, $"The read did not wait for the second reload: {read.Exception?.InnerException?.Message}");

        _lifecycle.Enter(LatticeDatabaseStateEnum.Ready);
        _waits.End();
        await read.WaitAsync(Bound);
    }

    private void BeginReload()
    {
        _waits.Begin();
        _lifecycle.BeginReload();
    }

    // The read has seen that its time is up and has not said so yet.
    private async Task<Task> BeginWhenTheTimeIsUpAsync(HeldEngineCallback looking)
    {
        _time.Advance(ReloadReadTimeout);
        _time.OnNextTimestamp(looking.Hold);
        var read = OwnThread.Run(_waits.Wait);
        await looking.ReachedAsync(read);
        return read;
    }
}
