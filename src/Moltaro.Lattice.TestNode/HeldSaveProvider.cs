using System.Buffers;
using Moltaro.Lattice.PostgreSql;

namespace Moltaro.Lattice.TestNode;

// Passes every call to the PostgreSQL store, except that the second save of the saved base
// never reaches it: it reports that it started and waits until the process is killed.
internal sealed class HeldSaveProvider(string connectionString, string store) : ILatticePersistenceProvider
{
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public byte[] Catalog { get; private set; } = null!;

    // Completes when the second save started; the first one has committed by then.
    public Task Held => _held.Task;

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken)
    {
        var session = await new LatticePostgreSqlProvider(connectionString, store).OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken);
        Catalog = session.Catalog.ToArray();
        return new Session(session, _held);
    }

    private sealed class Session(ILatticePersistenceSession inner, TaskCompletionSource held) : ILatticePersistenceSession
    {
        private int _saves;

        public ReadOnlyMemory<byte> Catalog => inner.Catalog;

        public LatticePersistenceHead HeadAtOpen => inner.HeadAtOpen;

        public ValueTask<ulong> CommitAsync(
            ulong expectedSequence, long lastRootId, ReadOnlyMemory<byte> admissionState,
            ReadOnlyMemory<LatticePersistenceDecision> decisions, Action reportProgress, CancellationToken cancellationToken) =>
            inner.CommitAsync(expectedSequence, lastRootId, admissionState, decisions, reportProgress, cancellationToken);

        public ValueTask<LatticePersistenceReceipt?> FindReceiptAsync(
            LatticeOperationId operationId, CancellationToken cancellationToken) =>
            inner.FindReceiptAsync(operationId, cancellationToken);

        public IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
            ulong afterSequence, ulong throughSequence, CancellationToken cancellationToken) =>
            inner.ReadJournalAsync(afterSequence, throughSequence, cancellationToken);

        public IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync(CancellationToken cancellationToken) =>
            inner.ReadBaseAsync(cancellationToken);

        public async ValueTask SaveBaseAsync(
            ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots, Action reportProgress, CancellationToken cancellationToken)
        {
            if (++_saves == 2)
            {
                held.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            await inner.SaveBaseAsync(removedRootIds, roots, reportProgress, cancellationToken);
        }

        public ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken) =>
            inner.MoveBaseAsync(sequence, state, cancellationToken);

        public ValueTask<int> RemoveReceiptsAsync(long throughGeneration, int limit, CancellationToken cancellationToken) =>
            inner.RemoveReceiptsAsync(throughGeneration, limit, cancellationToken);

        public ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken) =>
            inner.ConfirmLeadershipAsync(cancellationToken);

        public ValueTask CloseAsync(CancellationToken cancellationToken) => inner.CloseAsync(cancellationToken);
    }
}
