using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Protection;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // The local observer and the child stream see only confirmed generations.
    // Normal calls read the current number without waiting behind a commit.
    public ValueTask<long> GenerationAsync(CancellationToken cancellationToken) =>
        _store is { RotationDue: true } store
            ? ConfirmTimeAsync(store, store.Now, cancellationToken)
            : ValueTask.FromResult(Generation);

    private async ValueTask<long> ConfirmTimeAsync(DurableStore store, long observed, CancellationToken cancellationToken)
    {
        // The turn may be held through a recovery of the store, which a write waits for.
        using var deadline = store.TurnDeadline();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        var hold = default(Hold);
        try
        {
            await store.EnterAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, "Waiting to update the admission clock timed out.");
        }

        try
        {
            if (_lifecycle.Read().IsFaulted)
            {
                throw InstanceLifecycle.FaultedRefusal();
            }

            await store.AdvanceAsync(observed, cancellationToken).ConfigureAwait(false);
            return store.Generation;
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
                var expired = receipt is { } found
                    ? state.Floor >= found.Admission.ExpiresAt.UtcTicks
                    : !state.Accepts(id.Generation);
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
