using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// One acquisition per test instance. The hooks can hold either side of the session
// handoff and report a failure even after the engine has cancelled the call.
internal sealed class ControlledProvider : ILatticePersistenceProvider, ILatticePersistenceSession
{
    public byte[]? Saved { get; init; }
    public byte[]? Candidate { get; private set; }
    public Func<CancellationToken, Task>? Acquiring { get; init; }
    public Func<CancellationToken, Task>? Releasing { get; init; }
    public int OpenCalls { get; private set; }
    public int CloseCalls { get; private set; }
    public bool CancelledAtClose { get; private set; }
    public bool Released { get; private set; }

    public ReadOnlyMemory<byte> Catalog => Saved ?? Candidate ?? throw new InvalidOperationException();

    public LatticeDatabaseOptions Options(LatticeSchema? schema = null, TimeSpan? timeout = null) => new()
    {
        PersistenceProvider = this,
        Schema = schema,
        OpenTimeout = timeout ?? TestWait.Bound,
    };

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, CancellationToken cancellationToken)
    {
        OpenCalls++;
        Candidate = initialCatalog?.ToArray();
        if (Acquiring is not null)
        {
            await Acquiring(cancellationToken);
        }

        return this;
    }

    public LatticePersistenceHead HeadAtOpen => default;

    public ValueTask<bool> AdmitAsync(
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceAdmission> admissions,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public ValueTask<LatticePersistenceReceipt?> FindReceiptAsync(
        LatticeOperationId operationId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
        ulong afterSequence, ulong throughSequence, CancellationToken cancellationToken) => throw new NotSupportedException();

    public async ValueTask CloseAsync(CancellationToken cancellationToken)
    {
        CloseCalls++;
        CancelledAtClose = cancellationToken.IsCancellationRequested;
        try
        {
            if (Releasing is not null)
            {
                await Releasing(cancellationToken);
            }
        }
        finally
        {
            Released = true;
        }
    }
}
