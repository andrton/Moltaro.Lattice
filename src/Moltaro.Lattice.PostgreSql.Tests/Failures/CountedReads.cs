using System.Buffers;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A provider that passes everything to the store it is given and counts what the engine has taken from the reads of the
// journal and of the base: an entry or an image is taken once the engine asks for the next one.
internal sealed class CountedReads(ILatticePersistenceProvider store) : ILatticePersistenceProvider
{
    private int _taken;

    public int Taken => Volatile.Read(ref _taken);

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
        new Session(await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken), this);

    // The reads carry the token they were called with.
    private async IAsyncEnumerable<T> CountAsync<T>(IAsyncEnumerable<T> read)
    {
        await foreach (var item in read)
        {
            yield return item;
            Interlocked.Increment(ref _taken);
        }
    }

    private sealed class Session(ILatticePersistenceSession inner, CountedReads reads) : PassingSession(inner)
    {
        public override IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
            ulong afterSequence, ulong throughSequence, CancellationToken cancellationToken) =>
            reads.CountAsync(base.ReadJournalAsync(afterSequence, throughSequence, cancellationToken));

        public override IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync(CancellationToken cancellationToken) =>
            reads.CountAsync(base.ReadBaseAsync(cancellationToken));
    }
}
