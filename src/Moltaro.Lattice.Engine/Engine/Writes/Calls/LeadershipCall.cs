namespace Moltaro.Lattice.Engine.Writes.Calls;

// The question whether the session still leads its store.
internal sealed class LeadershipCall(ILatticePersistenceSession session) : SessionCall<bool>
{
    protected override ValueTask<bool> MakeAsync(CancellationToken cancellationToken) => session.ConfirmLeadershipAsync(cancellationToken);
}
