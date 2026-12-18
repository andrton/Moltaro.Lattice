using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Protection;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // The receipts one call of the retirement removes, each call in a turn of its own so that the writes go on
    // between two of them.
    private const int ReceiptsPerRemoval = 1_000;

    // The local observer and a write see only confirmed generations, and rotate a due one before an ID is issued;
    // the child stream reads Generation, which the master's own work rotates (MaintainGenerationsAsync).
    public ValueTask<long> GenerationAsync(CancellationToken cancellationToken) =>
        _store is { RotationDue: true } store
            ? ConfirmTimeAsync(store, store.Now, cancellationToken)
            : ValueTask.FromResult(Generation);

    private ValueTask<long> ConfirmTimeAsync(DurableStore store, long observed, CancellationToken cancellationToken) =>
        InTurnAsync(store, async token =>
        {
            await store.AdvanceAsync(observed, token).ConfigureAwait(false);
            return store.Generation;
        }, cancellationToken);

    // The master's own work beside the check of its leadership: rotates a due generation, then retires those that
    // have expired (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering"), until the close.
    public async Task MaintainGenerationsAsync()
    {
        var closing = _store!.Closing;
        await GenerationAsync(closing).ConfigureAwait(false);
        await RetireReceiptsAsync(closing).ConfigureAwait(false);
    }

    // Marks the expired generations retired by a commit of its own, then removes their receipts, ReceiptsPerRemoval
    // at a time; the number removed.
    public async Task<int> RetireReceiptsAsync(CancellationToken cancellationToken)
    {
        var store = _store!;
        await InTurnAsync(store, async token =>
        {
            await store.MarkRetiredAsync(token).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);

        var removed = 0;
        while (true)
        {
            var count = await InTurnAsync(store, token => store.RemoveRetiredAsync(ReceiptsPerRemoval, token), cancellationToken)
                .ConfigureAwait(false);
            removed += count;
            if (count < ReceiptsPerRemoval)
            {
                return removed;
            }
        }
    }

    // Runs work in a turn of the store. The turn may be held through a recovery of the store, which a write waits
    // for; a failure that ended the store faults the master.
    private async ValueTask<T> InTurnAsync<T>(DurableStore store, Func<CancellationToken, ValueTask<T>> work,
        CancellationToken cancellationToken)
    {
        using var deadline = store.TurnDeadline();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        var hold = default(Hold);
        try
        {
            await store.EnterAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, "Waiting for the turn of the store timed out.");
        }

        try
        {
            if (_lifecycle.Read().IsFaulted)
            {
                throw InstanceLifecycle.FaultedRefusal();
            }

            return await work(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (store.Ended)
            {
                lock (_writes)
                {
                    FaultStore(ref hold);
                }
            }

            throw DurableStore.StorageFailure(exception, dispatched: false);
        }
        finally
        {
            store.Leave();
            CarryOutDecisions(ref hold);
        }
    }

    private async ValueTask<LatticeWriteResult> AdmitAfterRotationAsync(WriteSubmission submission, long started,
        LatticeSession? session, CloseBarrier.Scope scope, CancellationToken cancellationToken)
    {
        try
        {
            await GenerationAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            scope.Dispose();
            throw;
        }

        var result = Identify(submission, default, started, false, session, scope, cancellationToken);
        submission = default;
        return await result.ConfigureAwait(false);
    }

    public ValueTask<LatticeOperationStatus> StatusAsync(LatticeOperationId id, CancellationToken cancellationToken)
    {
        if (_store is null)
        {
            return ValueTask.FromResult(_receipts!.Status(id));
        }

        lock (_writes)
        {
            _lifecycle.Read().ThrowIfNotReady();
            // Nothing is durable before the group of an active attempt commits.
            if (_store.Admissions.Find(id) is not null)
            {
                return ValueTask.FromResult(new LatticeOperationStatus(LatticeOperationStateEnum.Unknown));
            }
        }

        return LookupReceiptAsync(_store, id, cancellationToken);
    }

    private async ValueTask<LatticeOperationStatus> LookupReceiptAsync(DurableStore store, LatticeOperationId id,
        CancellationToken cancellationToken)
    {
        using var scope = _barrier.Enter();
        var started = _operationTime.GetTimestamp();
        using var deadline = store.Deadline();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        var hold = default(Hold);
        try
        {
            await store.EnterAsync(linked.Token).ConfigureAwait(false);
            try
            {
                _lifecycle.Read().ThrowIfNotReady();
                if (Elapsed())
                {
                    return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
                }

                var receipt = await store.FindAsync(id, linked.Token).ConfigureAwait(false);
                if (Elapsed())
                {
                    return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
                }

                var state = store.Candidate();
                var expired = state.Expired(id, receipt);
                if (expired)
                {
                    try
                    {
                        // A status request has one deadline, including any
                        // transition needed to establish expiry.
                        await store.AdvanceAsync(state.Floor, deadline.Token).ConfigureAwait(false);
                    }
                    catch when (store.Ended)
                    {
                        lock (_writes)
                        {
                            FaultStore(ref hold);
                        }

                        throw;
                    }
                }

                if (Elapsed())
                {
                    return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
                }

                if (expired)
                {
                    return new LatticeOperationStatus(LatticeOperationStateEnum.Expired);
                }

                if (receipt is not { } value)
                {
                    return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
                }

                return DurableOutcome.Decode(value).Status();
            }
            finally
            {
                store.Leave();
                CarryOutDecisions(ref hold);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or LatticeException or IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
        }

        bool Elapsed()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return deadline.IsCancellationRequested || store.TimedOut(started);
        }
    }
}
