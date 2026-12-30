using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

[Collection<ManagedAllocationCollection>]
public sealed class LockCancellationAllocationTests
{
    [Fact]
    public async Task Cancelling_queued_requests_does_not_allocate_per_outstanding_write_on_each_cancel()
    {
        await using var master = await OpenAsync(new ControlledTime());
        await using var blocker = await master.Locks.AcquireExclusiveAsync("team").AsTask().WaitAsync(Bound);
        var connection = Connect(master);
        ulong last = 0;
        await CancelQueuedAsync();
        var baseline = await CancelQueuedAsync();

        var attempts = new ForwardedDelete[512];
        for (var index = 0; index < attempts.Length; index++)
        {
            attempts[index] = new ForwardedDelete(master, key: index + 1);
            Assert.True(connection.TryRegister(attempts[index].Origin));
        }

        var loaded = await CancelQueuedAsync();
        foreach (var attempt in attempts)
        {
            attempt.Origin.ReleaseInput();
        }

        connection.End();

        // Allow one reference per outstanding write across the entire series,
        // well below the cost of retaining one per write on each cancellation.
        Assert.True(loaded <= baseline + attempts.Length * IntPtr.Size,
            $"Cancelling 16 waiters allocated {baseline} bytes without writes and {loaded} with {attempts.Length} writes.");

        async Task<long> CancelQueuedAsync()
        {
            long bytes = 0;
            for (var index = 0; index < 16; index++)
            {
                var id = ++last;
                var queued = connection.AcceptAsync(Acquire(id, timeout: Bound)).AsTask();
                Assert.False(queued.IsCompleted);
                var cancel = Cancel(id);
                var before = GC.GetAllocatedBytesForCurrentThread();
                var reply = connection.AcceptAsync(cancel);
                bytes += GC.GetAllocatedBytesForCurrentThread() - before;

                Assert.Equal(Retired(id), await reply.AsTask().WaitAsync(Bound));
                Assert.Equal(Retired(id), await queued.WaitAsync(Bound));
            }

            return bytes;
        }
    }
}
