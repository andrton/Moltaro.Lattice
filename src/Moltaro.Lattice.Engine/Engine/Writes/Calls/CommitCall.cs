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
    private volatile LatticeException? _rejection;

    public CommitCall(ILatticePersistenceSession session, ulong expectedSequence, long lastRoot, byte[] admissionState, LentDecisions? decisions)
    {
        _session = session;
        _expectedSequence = expectedSequence;
        _lastRoot = lastRoot;
        _admissionState = admissionState;
        _decisions = decisions;
        decisions?.Lend();
    }

    // The word of the store that it rolled this very commit back; null without it. It can come after the call was given up.
    public LatticeException? Rejection => _rejection;

    protected override bool OutlastsToken => true;

    protected override bool ChangesStore => true;

    protected override ValueTask<ulong> MakeAsync(CancellationToken cancellationToken) =>
        _session.CommitAsync(_expectedSequence, _lastRoot, _admissionState, _decisions?.Memory ?? default, Report, cancellationToken);

    // Every other failure leaves open what became of the commit or, as a lost leadership, says nothing about the group.
    protected override void Failed(Exception failure)
    {
        if (failure is LatticeException { Error: LatticeErrorEnum.Unavailable } rejection)
        {
            _rejection = rejection;
        }
    }

    // A provider can keep the report of its progress, and this call with it.
    protected override void LetGo()
    {
        _decisions?.LetGo();
        _decisions = null;
        _admissionState = null;
    }
}
