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

        // A child that loads again has no connection to ask over: it does not know, as after every loss of its master.
        ThrowIfNotOpen();
        var instance = Part(_instance);
        if (id.History != instance.Clock.History)
        {
            throw PositionClock.OtherHistory();
        }

        return instance.Forwarder is { } forwarder
            ? await forwarder.StatusAsync(id, cancellationToken).ConfigureAwait(false)
            : await instance.Parts!.Coordinator.StatusAsync(id, cancellationToken).ConfigureAwait(false);
    }

    // For a child: the ID a repeat gives, or a new one of the generation supplied by the master. The master
    // captures its local calls after reserving a place for a single delete.
    internal LatticeOperationId OperationId(LatticeOperationId repeatOf)
    {
        var history = ReadyParts().Clock.History;
        if (repeatOf.IsValid)
        {
            if (repeatOf.History != history)
            {
                throw PositionClock.OtherHistory();
            }

            return repeatOf;
        }

        var id = new LatticeOperationId(history, Part(_instance).Forwarder!.Generation, Guid.NewGuid());
        _options.OperationSubmitting?.Invoke(id);
        return id;
    }
}
