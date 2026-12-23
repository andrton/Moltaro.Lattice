using System.Net;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Addresses;

// The lookup of the host of a ListenUri goes on after the open has ended, because the system may not end it when asked
// to. How it then ends concerns nobody: an application that stops on TaskScheduler.UnobservedTaskException is not told
// of it.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class AbandonedLookupTests
{
    private const string Failure = "The lookup the open had left has failed.";

    [Theory]
    [InlineData(false, "timeout")]
    [InlineData(false, "token")]
    [InlineData(false, "close")]
    [InlineData(true, "timeout")]
    [InlineData(true, "token")]
    [InlineData(true, "close")]
    public Task A_lookup_that_fails_after_the_open_left_it_leaves_no_unobserved_exception(bool durable, string end) =>
        UnobservedFailures.ExpectNoneAsync(Failure, async () =>
        {
            var failed = await AbandonAsync(durable, end);

            // Its failure is reported only once nothing refers to the lookup any more.
            await Eventually.HoldsAsync(() =>
            {
                GC.Collect();
                return !failed.IsAlive;
            }, "The lookup that failed is still reachable.");
        });

    private static async Task<WeakReference> AbandonAsync(bool durable, string end)
    {
        var time = new ControlledTime();
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookup = new TaskCompletionSource<IPAddress[]>();
        using var caller = new CancellationTokenSource();
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = durable ? LatticePersistenceModeEnum.Durable : LatticePersistenceModeEnum.MemoryOnly,
            PersistenceProvider = durable ? new ControlledProvider() : null,
            Schema = PieceSchema.Schema,
            ListenUri = new Uri("lattice://localhost:0"),
        };
        await using var master = EngineDatabase.Create(options, new EngineTestInputs
        {
            DeliveryTime = time,
            ResolveListenHostAsync = (_, _) =>
            {
                begun.SetResult();
                return lookup.Task;
            },
        });

        var opening = master.OpenAsync(caller.Token).AsTask();
        await begun.Task.WaitAsync(Bound);
        var closing = Task.CompletedTask;
        switch (end)
        {
            case "timeout":
                time.Advance(options.OpenTimeout);
                time.DeliverDueTimers();
                break;

            case "token":
                await caller.CancelAsync();
                break;

            default:
                closing = master.CloseAsync().AsTask();
                break;
        }

        await Assert.ThrowsAnyAsync<Exception>(() => opening.WaitAsync(Bound));
        await closing.WaitAsync(Bound);
        Assert.False(lookup.Task.IsCompleted);
        lookup.SetException(new InvalidOperationException(Failure));
        return new WeakReference(lookup.Task);
    }
}
