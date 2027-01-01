namespace Moltaro.Lattice.Engine.Persistence.Calls;

// One move of the position of the base. Nothing is lent to it: the provider returns at its token, and with success once the
// move is confirmed, whatever it still does behind it.
internal sealed class MoveCall(ILatticePersistenceSession session, CallsOut callsOut, ulong position, byte[] state)
    : CheckpointCall(session, callsOut, batch: null)
{
    protected override ValueTask SendAsync(CancellationToken cancellationToken) =>
        Session.MoveBaseAsync(position, state, cancellationToken);
}
