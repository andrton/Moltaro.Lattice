using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

// A caller's token ends the caller's wait and never the connection that holds the store, also when its write
// without an ID first commits the rotation of a due generation (WriteCoordinator.AdmitAfterRotationAsync). The
// session ends its connection when the token of a call in flight fires, as the PostgreSQL provider does; a
// confirmation of the leadership connects it again, and is what the test counts as a reconnect.
public sealed class CancelledRotationTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task A_write_without_an_ID_cancelled_while_the_due_rotation_commits_leaves_the_connection_of_the_store_and_the_next_write_commits_on_it()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, leadership: new ControlledTime());
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));

        // The generation is due, and the master's own work does not rotate it: its timers are not delivered.
        time.Advance(2 * WriteCoordinator.GenerationDuration);

        var connected = true;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Confirming = _ =>
        {
            Volatile.Write(ref connected, true);
            return Task.FromResult(true);
        };
        provider.Committing = async token =>
        {
            if (!Volatile.Read(ref connected))
            {
                throw new LatticeException(LatticeErrorEnum.LeadershipLost, "The connection of the store has ended.");
            }

            if (reached.TrySetResult())
            {
                try
                {
                    await release.Task.WaitAsync(token).WaitAsync(Bound);
                }
                catch (OperationCanceledException)
                {
                    Volatile.Write(ref connected, false);
                    throw;
                }
            }
        };

        var confirmations = provider.Confirmations;
        var stateCommits = provider.StateCommits;
        using var cancel = new CancellationTokenSource();
        var write = pieces.InsertAsync(PieceSchema.Of(2, 4), cancel.Token).AsTask();
        await reached.Task.WaitAsync(Bound);
        Assert.Equal(stateCommits + 1, provider.StateCommits);

        // The caller stops waiting while the commit of the rotation is still held.
        await cancel.CancelAsync();
        var cancelled = await Record.ExceptionAsync(() => write.WaitAsync(Bound));

        release.SetResult();
        var next = await pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask().WaitAsync(Bound);

        Assert.True(next.Changed);
        Assert.True(confirmations == provider.Confirmations, "The store was connected again before the next write committed.");
        Assert.IsAssignableFrom<OperationCanceledException>(cancelled);
    }
}
