using static Moltaro.Lattice.TestSupport.Concurrency.AdvisoryLocks;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Tests.Database;

public sealed class ChildLockTests
{
    [Fact(Skip = Planned)]
    public async Task A_departing_child_loses_its_grant_and_its_old_handle_cannot_release_a_new_holder()
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback);
        await using var owner = await TestData.OpenChildAsync(master.ListenUri!);
        await using var next = await TestData.OpenChildAsync(master.ListenUri!);
        const string name = "department:42";
        var first = await owner.Locks.AcquireExclusiveAsync(name);
        var lost = first.LockLostToken;
        Assert.Null(await next.Locks.TryAcquireSharedAsync(name));
        Assert.Null(await next.Locks.TryAcquireExclusiveAsync(name));
        await using var unrelated = await next.Locks.TryAcquireExclusiveAsync("department:43");
        Assert.NotNull(unrelated);

        var waiting = next.Locks.AcquireExclusiveAsync(name, Bound).AsTask();
        await owner.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.True(lost.IsCancellationRequested);
        await using var second = await waiting.WaitAsync(Bound);
        await first.DisposeAsync();
        Assert.Null(await master.Locks.TryAcquireSharedAsync(name));
        Assert.False(second.LockLostToken.IsCancellationRequested);
        Assert.False(unrelated.LockLostToken.IsCancellationRequested);
    }
}
