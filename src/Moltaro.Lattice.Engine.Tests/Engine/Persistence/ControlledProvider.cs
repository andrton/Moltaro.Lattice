using System.Buffers;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// One store, reopened by the same test. The engine serializes session calls.
// Hooks pause before a transaction or simulate a lost response after commit.
// The test only inspects the store between calls or while the engine is paused.
internal sealed class ControlledProvider : ILatticePersistenceProvider, ILatticePersistenceSession
{
    private byte[]? _catalog;
    private int _busy;

    public byte[]? Saved { get; init; }
    public byte[]? Candidate { get; private set; }
    public Func<CancellationToken, Task>? Acquiring { get; init; }
    public Func<CancellationToken, Task>? Releasing { get; init; }
    public int OpenCalls { get; private set; }
    public int CloseCalls { get; private set; }
    public bool CancelledAtClose { get; private set; }
    public bool Released { get; private set; }

    public ReadOnlyMemory<byte> Catalog => _catalog ?? throw new InvalidOperationException();
    public LatticePersistenceHead HeadAtOpen { get; private set; }
    public LatticePersistenceHead Head { get; set; }
    public Dictionary<LatticeOperationId, LatticePersistenceReceipt> Receipts { get; } = [];
    public List<LatticeJournalEntry> Journal { get; } = [];

    // Every commit with operations, in call order. A commit without operations only counts.
    public List<LatticeOperationId[]> Commits { get; } = [];
    public int StateCommits { get; private set; }
    public List<LatticeOperationId> Lookups { get; } = [];

    public Func<CancellationToken, Task>? Reading { get; set; }
    public IEnumerable<LatticeJournalEntry>? BorrowedJournal { get; set; }
    public Func<CancellationToken, Task>? LookingUp { get; set; }
    public Func<CancellationToken, Task>? Committing { get; set; }
    public Action? Committed { get; set; }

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

        Released = false;
        _catalog ??= Saved ?? Candidate;
        HeadAtOpen = Head;
        return this;
    }

    public async ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        CancellationToken cancellationToken)
    {
        Enter();
        try
        {
            Assert.Equal(Head.Sequence, expectedSequence);
            Assert.True(lastRootId >= Head.LastRootId);
            Assert.False(admissionState.IsEmpty);
            var state = admissionState.ToArray();
            var group = decisions.ToArray();
            var ids = group.Select(decision => decision.Admission.OperationId).ToArray();
            Assert.Equal(ids.Length, ids.Distinct().Count());
            if (ids.Length == 0)
            {
                StateCommits++;
            }
            else
            {
                Commits.Add(ids);
            }

            if (Committing is not null)
            {
                await Committing(cancellationToken);
            }

            if (ids.Any(Receipts.ContainsKey))
            {
                throw new LatticeException(LatticeErrorEnum.Unavailable, "An operation of the group already has a receipt.");
            }

            var sequence = expectedSequence;
            foreach (var decision in group)
            {
                var admission = decision.Admission;
                Assert.Equal(32, admission.Fingerprint.Length);
                Assert.True(admission.AdmittedAt < admission.ExpiresAt);
                Assert.False(decision.Outcome.IsEmpty);
                var receipt = LatticeOperationStateEnum.Rejected;
                ulong? position = null;
                if (decision.Effects is { } effects)
                {
                    Assert.False(effects.IsEmpty);
                    receipt = LatticeOperationStateEnum.Committed;
                    position = checked(++sequence);
                    Journal.Add(new(sequence, admission.OperationId, new ReadOnlySequence<byte>(effects.ToArray())));
                }

                var owned = admission with { Fingerprint = admission.Fingerprint.ToArray() };
                Receipts.Add(admission.OperationId, new(owned, receipt, position, decision.Outcome.ToArray()));
            }

            if (sequence == expectedSequence)
            {
                Assert.Equal(Head.LastRootId, lastRootId);
            }

            Head = new LatticePersistenceHead(sequence, lastRootId, state);
            Committed?.Invoke();
            return sequence;
        }
        finally
        {
            Leave();
        }
    }

    public async ValueTask<LatticePersistenceReceipt?> FindReceiptAsync(
        LatticeOperationId operationId, CancellationToken cancellationToken)
    {
        Enter();
        try
        {
            Lookups.Add(operationId);
            if (LookingUp is not null)
            {
                await LookingUp(cancellationToken);
            }

            return Receipts.TryGetValue(operationId, out var receipt) ? receipt : null;
        }
        finally
        {
            Leave();
        }
    }

    public async IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
        ulong afterSequence, ulong throughSequence, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Enter();
        try
        {
            Assert.Equal(0UL, afterSequence);
            Assert.Equal(HeadAtOpen.Sequence, throughSequence);
            if (Reading is not null)
            {
                await Reading(cancellationToken);
            }

            foreach (var entry in BorrowedJournal ?? Journal)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return entry;
            }
        }
        finally
        {
            Leave();
        }
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken)
    {
        Enter();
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
            Leave();
        }
    }

    private void Enter()
    {
        Assert.False(Released);
        Assert.Equal(0, Interlocked.Exchange(ref _busy, 1));
    }

    private void Leave() => Volatile.Write(ref _busy, 0);
}
