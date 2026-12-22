using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// A caller that cancels stops waiting for a call to the store, which goes on to its own end (ILatticeDatabase,
// GetOperationStatusAsync). How that call then ends concerns nobody: an application that stops on
// TaskScheduler.UnobservedTaskException is not told of it.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class AbandonedCallTests
{
    private const string Failure = "The store refused the lookup its caller had left.";

    [Fact]
    public async Task A_lookup_that_fails_after_its_caller_stopped_waiting_leaves_no_unobserved_exception()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
        var unobserved = new ConcurrentQueue<Exception>();
        void Note(object? sender, UnobservedTaskExceptionEventArgs args) => unobserved.Enqueue(args.Exception);

        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            await AbandonAsync(master, provider, written.OperationId);

            // The turn is free again, so the call its caller left has ended.
            Assert.Equal(LatticeOperationStateEnum.Committed, (await master.GetOperationStatusAsync(written.OperationId)).State);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }

        Assert.DoesNotContain(unobserved, error => error.ToString().Contains(Failure, StringComparison.Ordinal));
    }

    private static async Task AbandonAsync(EngineDatabase master, ControlledProvider provider, LatticeOperationId id)
    {
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.LookingUp = async _ =>
        {
            provider.LookingUp = null;
            begun.SetResult();
            await release.Task.WaitAsync(Bound);
            throw new LatticeException(LatticeErrorEnum.Unavailable, Failure);
        };

        using var caller = new CancellationTokenSource();
        var status = master.GetOperationStatusAsync(id, caller.Token).AsTask();
        await begun.Task.WaitAsync(Bound);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => status.WaitAsync(Bound));
        release.SetResult();
    }
}
