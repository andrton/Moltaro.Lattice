using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

[Collection<ManagedAllocationCollection>]
public sealed class LockJoinCostTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1)]
    [InlineData(2_048)]
    public async Task The_registration_budget_covers_distinct_unsettled_originals(int count)
    {
        await using var master = await OpenAsync(new ControlledTime());
        var owner = Connect(master);
        await MeasureAsync();
        var bytes = await MeasureAsync();
        output.WriteLine($"{count} distinct unsettled registrations allocated {bytes} bytes.");
        Assert.True(bytes <= count * LockBudget.RegistrationBytes, $"Distinct joins allocated {bytes} bytes.");
        owner.End();

        async Task<long> MeasureAsync()
        {
            var requests = Enumerable.Range(1, count).Select(key => new ForwardedDelete(master, key).Origin).ToArray();
            var originals = requests.Select(_ => new TaskCompletionSource()).ToArray();
            var before = GC.GetAllocatedBytesForCurrentThread();
            Task? settled = null;
            for (var index = 0; index < count; index++)
            {
                var request = requests[index];
                if (!owner.TryRegister(request))
                {
                    Assert.Fail("The live connection refused a complete write.");
                }

                settled = request.Attempt!.Settlement;
                request.Observe(originals[index].Task);
                request.ReleaseInput();
            }

            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            foreach (var original in originals)
            {
                original.SetResult();
            }

            await settled!.WaitAsync(Bound);
            return bytes;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task Repeated_expired_in_place_deletes_do_not_keep_another_subscription_per_retry(int distinct)
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var owner = Connect(master);
        Assert.Equal(LockReplyKindEnum.Granted, (await owner.AcceptAsync(Acquire(1))).Kind);
        var requests = Enumerable.Range(1, distinct).Select(key => new ForwardedDelete(master, key).Origin).ToArray();
        var originals = requests.Select(_ => new TaskCompletionSource<OperationAnswer>()).ToArray();
        foreach (var request in requests)
        {
            request.ReleaseInput();
        }

        using var full = LoadRoom.Leave(master, 0);
        var started = time.GetTimestamp();
        var limit = TimeSpan.FromSeconds(1);
        time.Advance(limit);
        long bytes = 0;
        const int Retries = 1_024;
        for (var index = 0; index < distinct + Retries; index++)
        {
            var key = index % distinct;
            var request = requests[key];
            var retry = new ForwardedOrigin(request.Replies, (ulong)index + 1, default, master.Budget,
                0, request.Estimate, request.Operation, request.Deadline);
            Assert.True(owner.TryRegister(retry));
            var join = new ValueTask<OperationAnswer>(originals[key].Task);
            var failure = await Assert.ThrowsAsync<LatticeException>(() => OperationReceipts.JoinAsync(join,
                request.Operation.Id, started, time, limit, CancellationToken.None, retry.Observe).AsTask());
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);

            // Measure only what remains to observe after a timeout, once
            // the group already covers every distinct original.
            var before = GC.GetAllocatedBytesForCurrentThread();
            retry.ReleaseInput();
            var added = GC.GetAllocatedBytesForCurrentThread() - before;
            if (index >= distinct)
            {
                bytes += added;
            }
        }

        var release = owner.AcceptAsync(Release(1)).AsTask();
        for (var index = 1; index < originals.Length; index++)
        {
            originals[index].SetResult(default);
        }

        Assert.False(release.IsCompleted);
        originals[0].SetResult(default);
        Assert.Equal(Retired(1), await release.WaitAsync(Bound));
        owner.End();
        output.WriteLine($"{Retries} extra retries across {distinct} IDs allocated {bytes} bytes on input release.");
        Assert.True(bytes <= LockBudget.RegistrationBytes, $"Repeated joins allocated {bytes} bytes.");
    }

    [Fact]
    public async Task A_later_groups_earlier_timeout_cannot_remove_the_original_from_the_first_release()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var owner = Connect(master);
        Assert.Equal(LockReplyKindEnum.Granted, (await owner.AcceptAsync(Acquire(1, "first"))).Kind);
        Assert.Equal(LockReplyKindEnum.Granted, (await owner.AcceptAsync(Acquire(2, "second"))).Kind);
        var original = new TaskCompletionSource();
        var other = new TaskCompletionSource();
        var first = new ForwardedDelete(master).Origin;
        var retry = new ForwardedDelete(master, id: first.Operation.Id).Origin;
        var different = new ForwardedDelete(master, key: 2).Origin;
        Assert.True(owner.TryRegister(first));
        var earlier = first.Attempt!.Settlement;
        var releaseFirst = owner.AcceptAsync(Release(1)).AsTask();
        Assert.True(owner.TryRegister(retry));
        Assert.True(owner.TryRegister(different));
        var later = retry.Attempt!.Settlement;
        var releaseSecond = owner.AcceptAsync(Release(2)).AsTask();

        retry.Observe(original.Task);
        retry.ReleaseInput();
        different.Observe(other.Task);
        different.ReleaseInput();
        first.Observe(original.Task);
        first.ReleaseInput();
        Assert.False(earlier.IsCompleted);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("first"));

        original.SetResult();
        Assert.Equal(Retired(1), await releaseFirst.WaitAsync(Bound));
        Assert.False(later.IsCompleted);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("second"));
        other.SetResult();
        Assert.Equal(Retired(2), await releaseSecond.WaitAsync(Bound));
        owner.End();
    }
}
