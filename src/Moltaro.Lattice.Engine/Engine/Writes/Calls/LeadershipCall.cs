namespace Moltaro.Lattice.Engine.Writes.Calls;

// The question whether the session still leads its store.
internal sealed class LeadershipCall(ILatticePersistenceSession session) : SessionCall<bool>
{
    protected override ValueTask<bool> MakeAsync(CancellationToken cancellationToken) => session.ConfirmLeadershipAsync(cancellationToken);

    // The only failure that says the store was reached (ILatticePersistenceSession.ConfirmLeadershipAsync).
    protected override bool IsAnswer(Exception failure) => failure is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome };
}
