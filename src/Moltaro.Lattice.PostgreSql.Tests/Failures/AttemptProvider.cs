using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A provider that passes every call to the store it is given. It ends the attempt of the first commit that carries a write when
// the test says so, as the timeout of the engine does, and counts those commits and how often the session was told that an
// earlier connection still holds its store.
internal sealed class AttemptProvider(ILatticePersistenceProvider store) : ILatticePersistenceProvider
{
    private readonly CancellationTokenSource _ending = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Task _beforeQuestions = Task.CompletedTask;
    private int _commits;
    private int _stillHeld;

    public int Commits => Volatile.Read(ref _commits);

    public int StillHeld => Volatile.Read(ref _stillHeld);

    // Completes once the first commit that carries a write has returned, also when the engine gave it up.
    public Task CommitEnded => _ended.Task;

    // What each question whether the session leads waits for before it goes to the store.
    public Task BeforeQuestions
    {
        set => _beforeQuestions = value;
    }

    // Returns once the commit has ended.
    public async Task EndCommitAsync()
    {
        await _ending.CancelAsync();
        await _ended.Task.WaitAsync(TestWait.Bound);
    }

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
        new Session(await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken), this);

    private sealed class Session(ILatticePersistenceSession inner, AttemptProvider provider) : PassingSession(inner)
    {
        public override async ValueTask<ulong> CommitAsync(
            ulong expectedSequence, long lastRootId, ReadOnlyMemory<byte> admissionState,
            ReadOnlyMemory<LatticePersistenceDecision> decisions, Action reportProgress, CancellationToken cancellationToken)
        {
            if (decisions.IsEmpty || Interlocked.Increment(ref provider._commits) > 1)
            {
                return await base.CommitAsync(expectedSequence, lastRootId, admissionState, decisions, reportProgress, cancellationToken);
            }

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, provider._ending.Token);
            try
            {
                return await base.CommitAsync(expectedSequence, lastRootId, admissionState, decisions, reportProgress, attempt.Token);
            }
            finally
            {
                provider._ended.TrySetResult();
            }
        }

        public override async ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken)
        {
            await provider._beforeQuestions.WaitAsync(cancellationToken);
            try
            {
                return await base.ConfirmLeadershipAsync(cancellationToken);
            }
            catch (LatticeException held) when (held.Message.Contains("still holds", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref provider._stillHeld);
                throw;
            }
        }
    }
}
