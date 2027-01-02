using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Writes.Calls;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Writes;

// The work of a Durable master on its store for itself, until its close or its fault
// (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering"). Persistence.RunningDurableMaster starts it.
internal sealed partial class DurableStore
{
    // The receipts one call of the retirement removes, each call in a turn of its own so that the writes go on
    // between two of them. A group of writes adds at most CommitGroup.MaxOperations receipts in its turn, so a
    // removal that runs whenever a backlog is left keeps up with sustained writes.
    private const int ReceiptsPerRemoval = 1_000;

    private readonly InstanceLifecycle _lifecycle = parts.Epochs.Lifecycle;

    // Confirms at every LeadershipCheckInterval, under the turn, that this master still leads its store, so
    // that a master whose session ended notices it even when nobody writes: it takes the store back while it
    // can, goes on while the store does not confirm and faults otherwise (CheckLeadershipAsync). Ends with the
    // close or the fault.
    public async Task WatchLeadershipAsync()
    {
        while (await WaitForCheckAsync().ConfigureAwait(false) && !_lifecycle.Read().IsFaulted)
        {
            try
            {
                await CheckLeadershipAsync().ConfigureAwait(false);
            }
            catch (Exception) when (_ended)
            {
                // A close that ended the wait leaves nothing to fault.
                if (_lifecycle.Read().IsClosed)
                {
                    return;
                }

                parts.Coordinator.FaultStore(leavesTurn: false);
                return;
            }
            catch (Exception)
            {
                // The close, or a turn not had within its deadline: the next check tries again.
            }
        }
    }

    // Rotates the generation when it is due, whatever the interval of the check of the leadership, and as soon as a store
    // that was away confirms, so the generation a child reads is one this master admits. The children learn it at once: a
    // child gives a new write the one it was told last, which a long absence leaves behind.
    public Task RotateGenerationsAsync() =>
        RepeatAsync(WaitForRotationAsync, async closing =>
        {
            await parts.Coordinator.GenerationAsync(closing).ConfigureAwait(false);
            parts.Delivery.Wake();
        });

    // Once a generation duration, retires the expired generations and removes their receipts, however long that takes.
    public Task RetireGenerationsAsync() =>
        RepeatAsync(WaitForRetirementAsync, RetireReceiptsAsync);

    // Runs the work after each wait until the close or a fault. A store that ended has faulted the master
    // (InTurnAsync); any other failure of the work, a turn not had in time or a store that refused, is tried again after
    // the next wait. A wait that fails ends it (Persistence.RunningDurableMaster.StartOwnWork).
    private async Task RepeatAsync(Func<ValueTask<bool>> wait, Func<CancellationToken, Task> work)
    {
        while (await wait().ConfigureAwait(false) && !_lifecycle.Read().IsFaulted)
        {
            try
            {
                await work(closing).ConfigureAwait(false);
            }
            catch (Exception) when (_ended)
            {
                return;
            }
            catch (Exception)
            {
                // Tried again after the next wait.
            }
        }
    }

    // Marks the expired generations retired by a commit of its own, then removes their receipts, ReceiptsPerRemoval
    // at a time; the number removed.
    public async Task<int> RetireReceiptsAsync(CancellationToken cancellationToken)
    {
        await InTurnAsync(async () =>
        {
            await MarkRetiredAsync().ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);

        var removed = 0;
        while (true)
        {
            var count = await InTurnAsync(() => RemoveRetiredAsync(ReceiptsPerRemoval), cancellationToken)
                .ConfigureAwait(false);
            removed += count;
            if (count < ReceiptsPerRemoval)
            {
                return removed;
            }
        }
    }

    // AdvanceAsync in a turn of its own; the generation after it.
    public ValueTask<long> ConfirmTimeAsync(long observed, CancellationToken cancellationToken) =>
        InTurnAsync(async () =>
        {
            await AdvanceAsync(observed).ConfigureAwait(false);
            return Generation;
        }, cancellationToken);

    // Runs work in a turn of the store. The token ends the wait for the turn and the caller's wait for the work, never
    // the work, which its attempts bound: a token that fires during a call ends the connection that holds the store. A
    // turn not had in time, or before a window ended in which the store did not confirm, gives Unavailable (StoreTurn).
    private async ValueTask<T> InTurnAsync<T>(Func<ValueTask<T>> work, CancellationToken cancellationToken)
    {
        await EnterAsync(cancellationToken, endsWithWindow: true).ConfigureAwait(false);

        return await RunInTurnAsync(work).WaitOrLeaveAsync(cancellationToken).ConfigureAwait(false);
    }

    // Under the turn, which it leaves once the work has ended. The turn may be held through a recovery of the store,
    // which a write waits for; a failure that ended the store faults the master.
    private async Task<T> RunInTurnAsync<T>(Func<ValueTask<T>> work)
    {
        var faults = false;
        try
        {
            if (_lifecycle.Read().IsFaulted)
            {
                throw InstanceLifecycle.FaultedRefusal();
            }

            return await work().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            faults = _ended;
            throw StorageFailure(exception, dispatched: false);
        }
        finally
        {
            if (faults)
            {
                parts.Coordinator.FaultStore(leavesTurn: true);
            }
            else
            {
                Leave();
            }
        }
    }

    // For the check of the leadership: waits for the next one; false once the close has begun.
    private ValueTask<bool> WaitForCheckAsync() => WaitAsync(interval, leadershipTime);

    // For the rotation of the master's own work: waits until the current generation is due by the UTC clock, or a
    // generation duration when it is due already or not within one, and no longer than until an absence of the store ends
    // with a rotation due (ConfirmAsync); false once the close has begun. The clock, not Now, which stands still while the
    // clock is behind the confirmed floor; the bound measures again a clock that is far behind or is corrected.
    private async ValueTask<bool> WaitForRotationAsync()
    {
        var left = _state.UntilDue(time.GetUtcNow().UtcTicks);
        var period = WriteCoordinator.GenerationDuration;
        var delay = left > 0 && left < period.Ticks ? TimeSpan.FromTicks(left) : period;
        using var timer = new CancellationTokenSource(PeerDeadline.TimerDelay(delay), time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(closing, timer.Token);
        await _rotation.WaitAsync(either.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return !closing.IsCancellationRequested;
    }

    // For the retirement of the master's own work: waits a generation duration; false once the close has begun.
    private ValueTask<bool> WaitForRetirementAsync() => WaitAsync(WriteCoordinator.GenerationDuration, time);

    private async ValueTask<bool> WaitAsync(TimeSpan delay, TimeProvider clock)
    {
        try
        {
            // Task.Delay with a TimeProvider truncates to whole milliseconds: a rest below one would end at once, and
            // a rotation due in less than a millisecond would loop without a timer until that time.
            await Task.Delay(PeerDeadline.TimerDelay(delay), clock, closing).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
