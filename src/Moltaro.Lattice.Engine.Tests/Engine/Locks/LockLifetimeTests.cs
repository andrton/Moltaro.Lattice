using System.Runtime.CompilerServices;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.AdvisoryLocks;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

// Keep both possible owners of a forgotten reference alive through collection.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class LockLifetimeTests
{
    [Theory(Skip = Planned)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Completed_requests_release_names_even_when_their_caller_token_lives_on(bool expire)
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        using var caller = new CancellationTokenSource();
        var watched = await ObserveNamesAsync(master.Locks, time, caller.Token, expire);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.All(watched, name => Assert.False(name.IsAlive));
        GC.KeepAlive(master);
        GC.KeepAlive(caller);
    }

    // Keep the names, handles and pending tasks off the collecting stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<List<WeakReference>> ObserveNamesAsync(
        ILatticeLocks locks, ControlledTime time, CancellationToken token, bool expire)
    {
        var watched = new List<WeakReference>();
        var interval = TimeSpan.FromSeconds(1);
        for (var index = 0; index < 64; index++)
        {
            var ownerName = $"member:{index}";
            var waitingName = new string(ownerName.AsSpan());
            watched.Add(new WeakReference(ownerName));
            watched.Add(new WeakReference(waitingName));

            var owner = await locks.AcquireExclusiveAsync(ownerName, token);
            var waiting = locks.TryAcquireSharedAsync(waitingName, interval, token).AsTask();
            Assert.False(waiting.IsCompleted);
            if (expire)
            {
                time.Advance(interval);
                time.DeliverDueTimers();
                Assert.Null(await waiting.WaitAsync(Bound));
                await owner.DisposeAsync();
            }
            else
            {
                await owner.DisposeAsync();
                var shared = await waiting.WaitAsync(Bound);
                Assert.NotNull(shared);
                await shared.DisposeAsync();
            }
        }

        return watched;
    }
}
