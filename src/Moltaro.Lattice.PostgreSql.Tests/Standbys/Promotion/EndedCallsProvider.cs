using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Promotion;

// A provider that counts the commits and the questions for the leadership that have ended, however they did, so that a test
// can wait until a master has met the state of the servers it was given.
internal sealed class EndedCallsProvider(ILatticePersistenceProvider store) : ILatticePersistenceProvider
{
    private int _ended;

    public int Ended => Volatile.Read(ref _ended);

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
        new Session(await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken), this);

    private sealed class Session(ILatticePersistenceSession inner, EndedCallsProvider provider) : PassingSession(inner)
    {
        public override async ValueTask<ulong> CommitAsync(
            ulong expectedSequence, long lastRootId, ReadOnlyMemory<byte> admissionState,
            ReadOnlyMemory<LatticePersistenceDecision> decisions, Action reportProgress, CancellationToken cancellationToken)
        {
            try
            {
                return await base.CommitAsync(expectedSequence, lastRootId, admissionState, decisions, reportProgress, cancellationToken);
            }
            finally
            {
                Interlocked.Increment(ref provider._ended);
            }
        }

        public override async ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await base.ConfirmLeadershipAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Increment(ref provider._ended);
            }
        }
    }
}
