using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// A call to the store on a network gone silent ends by its token, and the provider may block in the token's callback
// before the call ends, as Npgsql does while its cancel request connects (milestone-1-engine-contract.md, "How a
// failure of the store ends"). The thread that cancels does not wait for that: the close and the application get it
// back at once, and the call ends on a thread of its own.
public sealed class BlockedCancellationTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task A_close_while_a_call_to_the_store_blocks_in_its_cancellation_returns_to_its_caller_at_once_and_ends_once_the_call_has_ended()
    {
        using var cancelling = new HeldEngineCallback();
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, leadership: leadership, interval: Interval);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);

        // The check of the leadership finds the store silent and recovers: its confirmation ends only by its token.
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Confirming = token => SilentAsync(token, cancelling, begun);
        await Eventually.HoldsAsync(() => leadership.ArmedTimers > 0, "The check of the leadership did not wait for its interval.");
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await begun.Task.WaitAsync(Bound);

        Task closing;
        try
        {
            var call = Task.Factory.StartNew(() => master.CloseAsync().AsTask(), CancellationToken.None,
                TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
            closing = await call.WaitAsync(Bound);
            await cancelling.ReachedAsync();
            Assert.False(cancelling.HasContinued, "The close returned only after the cancellation of the call ended.");
            Assert.False(closing.IsCompleted);
        }
        finally
        {
            cancelling.Release();
        }

        await closing.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
    }

    [Fact]
    public async Task Cancelling_an_open_while_its_call_to_the_store_blocks_in_its_cancellation_returns_at_once_and_the_open_ends_cancelled()
    {
        using var caller = new CancellationTokenSource();
        using var cancelling = new HeldEngineCallback();
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider { Acquiring = token => SilentAsync(token, cancelling, begun) };
        await using var master = EngineDatabase.Create(provider.Options(PieceSchema.Schema), new EngineTestInputs());
        var opening = master.OpenAsync(caller.Token).AsTask();
        await begun.Task.WaitAsync(Bound);

        try
        {
            var cancel = Task.Factory.StartNew(caller.Cancel, CancellationToken.None, TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);
            await cancel.WaitAsync(Bound);
            await cancelling.ReachedAsync();
            Assert.False(cancelling.HasContinued, "The cancellation of the open returned only after the call ended.");
        }
        finally
        {
            cancelling.Release();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(Bound));
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
    }

    // A call to a store that no longer answers: it ends only by its token, and the token's callback blocks until the
    // test releases it before the call ends.
    private static async Task<bool> SilentAsync(CancellationToken token, HeldEngineCallback cancelling, TaskCompletionSource begun)
    {
        var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (token.Register(() =>
        {
            cancelling.Hold();
            ended.TrySetCanceled(token);
        }))
        {
            begun.TrySetResult();
            return await ended.Task;
        }
    }
}
