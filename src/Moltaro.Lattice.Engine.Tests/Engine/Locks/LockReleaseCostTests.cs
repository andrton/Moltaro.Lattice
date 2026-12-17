using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

[Collection<ManagedAllocationCollection>]
public sealed class LockReleaseCostTests
{
    [Fact]
    public async Task Many_releases_cover_the_same_unsettled_writes_without_a_subscription_per_pair()
    {
        await using var master = await OpenAsync(new ControlledTime());
        await MeasureAsync(1);
        var one = await MeasureAsync(1);
        const int Count = 512;
        var many = await MeasureAsync(Count);

        // Room to copy all references a few times, but not once per grant.
        Assert.True(many <= one + 4 * Count * IntPtr.Size,
            $"32 releases allocated {one} bytes with one attempt and {many} with {Count}.");

        async Task<long> MeasureAsync(int count)
        {
            var owner = Connect(master);
            var calls = new Task<LockReply>[32];
            for (var index = 0; index < calls.Length; index++)
            {
                var id = (ulong)index + 1;
                var grant = await owner.AcceptAsync(Acquire(id, mode: LatticeLockModeEnum.Shared));
                Assert.Equal(LockReplyKindEnum.Granted, grant.Kind);
            }

            var inputs = Enumerable.Range(1, count).Select(key => new ForwardedDelete(master, key)).ToArray();
            foreach (var input in inputs)
            {
                Assert.True(owner.TryRegister(input.Origin));
            }

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var index = 0; index < calls.Length; index++)
            {
                calls[index] = owner.AcceptAsync(Release((ulong)index + 1)).AsTask();
            }

            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            for (var index = 1; index < inputs.Length; index++)
            {
                inputs[index].Origin.ReleaseInput();
            }

            Assert.All(calls, call => Assert.False(call.IsCompleted));
            Assert.Null(await master.Locks.TryAcquireExclusiveAsync("team"));
            inputs[0].Origin.ReleaseInput();
            var replies = await Task.WhenAll(calls).WaitAsync(Bound);
            Assert.All(replies, reply => Assert.Equal(LockReplyKindEnum.Retired, reply.Kind));
            owner.End();
            await using var acquired = await master.Locks.AcquireExclusiveAsync("team", TimeSpan.Zero);
            return bytes;
        }
    }
}
