using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

[Collection<ManagedAllocationCollection>]
public sealed class ForwardedRegistrationCostTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Sequential_forwarded_writes_allocate_nothing_for_registration_after_warmup()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var connection = Connect(master);
        const int Count = 2_048;
        Measure();
        var bytes = Measure();
        connection.End();
        output.WriteLine($"For {Count} sequential registrations and releases, {bytes} bytes allocated.");
        Assert.Equal(0, bytes);

        long Measure()
        {
            var requests = Enumerable.Range(1, Count).Select(key => new ForwardedDelete(master, key)).ToArray();
            var before = GC.GetAllocatedBytesForCurrentThread();
            foreach (var request in requests)
            {
                if (!connection.TryRegister(request.Origin))
                {
                    Assert.Fail("A live connection refused a complete write.");
                }

                request.Origin.ReleaseInput();
            }

            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_registration_charge_covers_a_burst_of_accepted_writes_until_settlement(bool joined)
    {
        const int Count = 2_048;
        await using var master = await OpenAsync(new ControlledTime());
        var settlements = new Task[Count];
        await MeasureAsync();
        var bytes = await MeasureAsync();
        output.WriteLine($"For {Count} registrations, {bytes} bytes allocated, {bytes / (double)Count:F1} per write.");
        Assert.True(bytes <= Count * LockBudget.RegistrationBytes,
            $"The burst allocated {bytes} bytes against {Count * LockBudget.RegistrationBytes} reserved.");

        async Task<long> MeasureAsync()
        {
            var requests = Enumerable.Range(1, Count).Select(key => new ForwardedDelete(master, key)).ToArray();
            var connection = Connect(master);
            var original = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var index = 0; index < Count; index++)
            {
                var origin = requests[index].Origin;
                if (!connection.TryRegister(origin))
                {
                    Assert.Fail("A live connection refused a complete write.");
                }

                settlements[index] = origin.Attempt!.Settlement;
                if (joined)
                {
                    origin.Observe(original.Task);
                }
            }

            foreach (var request in requests)
            {
                request.Origin.ReleaseInput();
            }

            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            original.SetResult();
            await Task.WhenAll(settlements).WaitAsync(Bound);
            connection.End();
            return bytes;
        }
    }
}
