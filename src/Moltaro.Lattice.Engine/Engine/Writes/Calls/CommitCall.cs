namespace Moltaro.Lattice.Engine.Writes.Calls;

// The commit of one group, or of the admission state alone. What it was lent goes back when the provider returns, whatever
// the master is by then.
internal sealed class CommitCall : SessionCall<ulong>
{
    private readonly ILatticePersistenceSession _session;
    private readonly ulong _expectedSequence;
    private readonly long _lastRoot;
    private byte[]? _admissionState;
    private LentDecisions? _decisions;

    public CommitCall(ILatticePersistenceSession session, ulong expectedSequence, long lastRoot, byte[] admissionState, LentDecisions? decisions)
    {
        _session = session;
        _expectedSequence = expectedSequence;
        _lastRoot = lastRoot;
        _admissionState = admissionState;
        _decisions = decisions;
        decisions?.Lend();
    }

    protected override bool OutlastsToken => true;

    protected override bool ChangesStore => true;

    protected override ValueTask<ulong> MakeAsync(CancellationToken cancellationToken) =>
        _session.CommitAsync(_expectedSequence, _lastRoot, _admissionState, _decisions?.Memory ?? default, Report, cancellationToken);

    // A provider can keep the report of its progress, and this call with it.
    protected override void LetGo()
    {
        _decisions?.LetGo();
        _decisions = null;
        _admissionState = null;
    }
}
