using Moltaro.Lattice.Engine.Positions;

namespace Moltaro.Lattice.Engine;

internal sealed partial class EngineDatabase
{
    public ValueTask<LatticeOperationStatus> GetOperationStatusAsync(
        LatticeOperationId id,
        CancellationToken cancellationToken = default)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException("The default value is not an operation ID.", nameof(id));
        }

        return LookupAsync(id, cancellationToken);
    }

    private async ValueTask<LatticeOperationStatus> LookupAsync(LatticeOperationId id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfNotReady();
        var parts = Part(_parts);
        if (id.History != parts.Clock.History)
        {
            throw PositionClock.OtherHistory();
        }

        return parts.Forwarder is { } forwarder
            ? await forwarder.StatusAsync(id, cancellationToken).ConfigureAwait(false)
            : await parts.Coordinator.StatusAsync(id, cancellationToken).ConfigureAwait(false);
    }

    // A child uses the generation supplied by the master. The master captures
    // its local calls after reserving a place for a single delete.
    internal LatticeOperationId OperationId(LatticeSession? session)
    {
        ThrowIfNotReady();
        var parts = Part(_parts);
        if (session?.RetryOperationId is { } retry)
        {
            if (retry.History != parts.Clock.History)
            {
                throw PositionClock.OtherHistory();
            }

            return retry;
        }

        var id = new LatticeOperationId(parts.Clock.History, parts.Forwarder!.Generation, Guid.NewGuid());
        _options.OperationSubmitting?.Invoke(id);
        return id;
    }
}
