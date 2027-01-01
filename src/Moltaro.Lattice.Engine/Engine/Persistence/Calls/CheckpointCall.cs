using Moltaro.Lattice.Engine.Writes.Calls;

namespace Moltaro.Lattice.Engine.Persistence.Calls;

// One call of a checkpoint to the session. It holds the batch it was lent, if any, until the provider has returned, whatever
// the checkpoint and the master are by then, and nothing else of the checkpoint. A call given up ends as cancelled: its
// checkpoint fails in one way, whatever became of the call (SessionCall.ChangesStore).
internal abstract class CheckpointCall : SessionCall<bool>
{
    protected CheckpointCall(ILatticePersistenceSession session, CheckpointBatch? batch)
    {
        Session = session;
        Batch = batch;
        batch?.Lend();
    }

    protected ILatticePersistenceSession Session { get; }

    protected CheckpointBatch? Batch { get; private set; }

    protected abstract ValueTask SendAsync(CancellationToken cancellationToken);

    protected sealed override async ValueTask<bool> MakeAsync(CancellationToken cancellationToken)
    {
        await SendAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    protected override void LetGo()
    {
        Batch?.LetGo();
        Batch = null;
    }
}
