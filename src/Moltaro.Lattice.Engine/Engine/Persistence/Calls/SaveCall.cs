namespace Moltaro.Lattice.Engine.Persistence.Calls;

// One save of the base: the removals and the roots given, both of the batch.
internal sealed class SaveCall : CheckpointCall
{
    private ReadOnlyMemory<long> _removals;
    private ReadOnlyMemory<LatticeSavedRoot> _roots;

    public SaveCall(ILatticePersistenceSession session, CallsOut callsOut, CheckpointBatch batch, ReadOnlyMemory<long> removals,
        ReadOnlyMemory<LatticeSavedRoot> roots)
        : base(session, callsOut, batch)
    {
        _removals = removals;
        _roots = roots;
    }

    protected override bool OutlastsToken => true;

    protected override ValueTask SendAsync(CancellationToken cancellationToken) =>
        Session.SaveBaseAsync(_removals, _roots, Report, cancellationToken);

    // A provider can keep the report of its progress, and this call with it.
    protected override void LetGo()
    {
        _removals = default;
        _roots = default;
        base.LetGo();
    }
}
