using System.Buffers;

namespace Moltaro.Lattice.TestSupport.Persistence;

// A session that passes every call to another one. A provider of the tests derives its session from it and replaces the
// calls it watches or holds.
internal abstract class PassingSession(ILatticePersistenceSession inner) : ILatticePersistenceSession
{
    public ReadOnlyMemory<byte> Catalog => inner.Catalog;

    public LatticePersistenceHead HeadAtOpen => inner.HeadAtOpen;

    public virtual ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId, ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions, Action reportProgress, CancellationToken cancellationToken) =>
        inner.CommitAsync(expectedSequence, lastRootId, admissionState, decisions, reportProgress, cancellationToken);

    public virtual ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> FindReceiptsAsync(
        ReadOnlyMemory<LatticeOperationId> operationIds, CancellationToken cancellationToken) =>
        inner.FindReceiptsAsync(operationIds, cancellationToken);

    public virtual IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
        ulong afterSequence, ulong throughSequence, CancellationToken cancellationToken) =>
        inner.ReadJournalAsync(afterSequence, throughSequence, cancellationToken);

    public virtual IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync(CancellationToken cancellationToken) =>
        inner.ReadBaseAsync(cancellationToken);

    public virtual ValueTask SaveBaseAsync(
        ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots, Action reportProgress,
        CancellationToken cancellationToken) =>
        inner.SaveBaseAsync(removedRootIds, roots, reportProgress, cancellationToken);

    public virtual ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken) =>
        inner.MoveBaseAsync(sequence, state, cancellationToken);

    public ValueTask<int> RemoveReceiptsAsync(long throughGeneration, int limit, CancellationToken cancellationToken) =>
        inner.RemoveReceiptsAsync(throughGeneration, limit, cancellationToken);

    public virtual ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken) => inner.ConfirmLeadershipAsync(cancellationToken);

    public virtual ValueTask CloseAsync(CancellationToken cancellationToken) => inner.CloseAsync(cancellationToken);
}
