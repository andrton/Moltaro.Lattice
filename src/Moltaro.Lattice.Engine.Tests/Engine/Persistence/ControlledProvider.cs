using System.Buffers;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// One store, reopened by the same test. The engine waits for one session call at a time and makes the next beside it only
// once its token has fired. It saves the base and reads the journal for it while other calls may run: those calls are
// counted apart, by the same rule. The gate keeps the head, the journal, the receipts and the base whole.
// Hooks pause before a transaction, or before its answer, or simulate a lost response after commit.
// The test only inspects the store between calls or while the engine is paused.
internal sealed class ControlledProvider : ILatticePersistenceProvider, ILatticePersistenceSession
{
    private readonly Lock _gate = new();
    private byte[]? _catalog;
    private LatticePersistenceHead _head;

    // Under the gate: the number and the token of the last call, whether it is out, and how many are out in all. A call the
    // engine has given up is known by its number, which is no longer the last.
    private long _lastCall;
    private CancellationToken _lastToken;
    private bool _busy;
    private int _callsOut;

    // The same of the calls for the base: a save, a move or a read of the journal.
    private long _lastBaseCall;
    private CancellationToken _lastBaseToken;
    private bool _baseBusy;
    private int _baseCallsOut;

    // Under the gate: a commit up to this number is decided. The store gave the leadership to a later call or a later open,
    // which it does only once the connection of every earlier commit has ended.
    private long _decided;

    // The commits and the transactions of the base the store holds, and those this session saw confirmed. Under the gate.
    private (long Commits, long Base) _held;
    private (long Commits, long Base) _confirmed;

    // An open reads the base and then the journal; a checkpoint never reads the base. So from a read of the
    // base until the next read of the journal, that read is the open's.
    private bool _opening;

    public byte[]? Saved { get; init; }
    public byte[]? Candidate { get; private set; }
    public Func<CancellationToken, Task>? Acquiring { get; set; }
    public Func<CancellationToken, Task>? Releasing { get; set; }
    public int OpenCalls { get; private set; }
    public int CloseCalls { get; private set; }
    public bool CancelledAtClose { get; private set; }
    public bool Released { get; private set; }

    public ReadOnlyMemory<byte> Catalog => _catalog ?? throw new InvalidOperationException();
    public LatticePersistenceHead HeadAtOpen { get; private set; }

    public LatticePersistenceHead Head
    {
        get
        {
            lock (_gate)
            {
                return _head;
            }
        }

        set
        {
            lock (_gate)
            {
                _head = value;
            }
        }
    }

    // Changes the head that an open gives the engine, and not the store, for a line no store may give.
    public Func<LatticePersistenceHead, LatticePersistenceHead>? GivenHead { get; set; }

    // The calls that have not returned, those the engine has given up included, without the saves and the reads.
    public int CallsOut
    {
        get
        {
            lock (_gate)
            {
                return _callsOut;
            }
        }
    }

    // The calls for the base that have not returned, those the engine has given up and the reads it has not left included.
    public int BaseCallsOut
    {
        get
        {
            lock (_gate)
            {
                return _baseCallsOut;
            }
        }
    }

    // Whether a call was made beside one whose token had not fired. The engine takes that failure for one of the store and may
    // recover from it, so a test asks here.
    public bool CalledBesideAnother { get; private set; }

    public Dictionary<LatticeOperationId, LatticePersistenceReceipt> Receipts { get; } = [];
    public List<LatticeJournalEntry> Journal { get; } = [];

    // The saved base: one row per entity type and canonical key, as a store keeps it.
    public Dictionary<(int TypeId, string Key), SavedRow> Base { get; } = [];

    // Every commit with operations, in call order. A commit without operations only counts.
    public List<LatticeOperationId[]> Commits { get; } = [];
    public int StateCommits { get; private set; }

    // Every commit, lookup and removal, in call order, with the operations of the commit or the lookup.
    public List<(StoreCallEnum Call, LatticeOperationId[] Ids)> Calls { get; } = [];

    // Whether a commit did not begin where the store ends. The engine takes that failure for an unknown outcome and may
    // recover from it, so a test asks here.
    public bool CameOutOfSequence { get; private set; }

    // Every lookup of receipts, in call order: one query each, with the operations it asked for.
    public List<LatticeOperationId[]> LookupCalls { get; } = [];

    // Every operation looked up, in call order.
    public IReadOnlyList<LatticeOperationId> Lookups => [.. LookupCalls.SelectMany(ids => ids)];

    // Every save of the base that reached the store, with what it removed and stored, and
    // every move of its position.
    public List<(long[] Removed, LatticeSavedRoot[] Roots)> Saves { get; } = [];
    public List<ulong> Moves { get; } = [];

    // What the last open read: the images of the base and the interval of the journal.
    public int BaseImagesRead { get; private set; }
    public (ulong After, ulong Through) JournalRead { get; private set; }
    public int JournalEntriesRead { get; private set; }

    // Every read of the journal, by an open or a checkpoint, in call order.
    public List<(ulong After, ulong Through)> JournalReads { get; } = [];

    public Func<CancellationToken, Task>? Reading { get; set; }

    // Called before each row a read of the base yields.
    public Func<CancellationToken, Task>? ReadingRow { get; set; }

    // Called before each entry a read of the journal yields.
    public Func<CancellationToken, Task>? ReadingEntry { get; set; }
    public IEnumerable<LatticeJournalEntry>? BorrowedJournal { get; set; }
    public Func<CancellationToken, Task>? LookingUp { get; set; }
    public Func<CancellationToken, Task>? Committing { get; set; }
    public Action? Committed { get; set; }

    // Called once the commit stands in the store and before the engine has the answer.
    public Func<CancellationToken, Task>? Answering { get; set; }

    // What the engine has lent to the last commit, as it was given. A test that looks for who holds it lets go of it here.
    public (ReadOnlyMemory<byte> AdmissionState, ReadOnlyMemory<LatticePersistenceDecision> Decisions) Lent { get; set; }

    // What the engine gave the commit in progress to report progress, so that a hook can stand for a store that keeps
    // taking it.
    public Action? CommitProgress { get; private set; }

    // Called with the number of saves that reached the store before this one. A failure
    // leaves the base unchanged.
    public Func<int, CancellationToken, Task>? Saving { get; set; }
    public Func<CancellationToken, Task>? Moving { get; set; }
    public Action? Moved { get; set; }

    // Called once the save or the move stands in the store and before the engine has the answer.
    public Func<CancellationToken, Task>? AnsweringSave { get; set; }
    public Func<CancellationToken, Task>? AnsweringMove { get; set; }

    // A save or a move that a hook holds past its token was on its way, and the store takes it late, unless the base was given
    // to a later call or a later open. Without this it never arrives.
    public bool TakesLateBaseCalls { get; init; }

    // As above, also behind a later save: the rule that our store keeps and the engine does not need for a move
    // (ILatticePersistenceSession.SaveBaseAsync).
    public bool TakesLateMovesBehindASave { get; init; }

    // What the engine has lent to the last save, as it was given. A test that looks for who holds it lets go of it here.
    public (ReadOnlyMemory<long> Removed, ReadOnlyMemory<LatticeSavedRoot> Roots) LentToSave { get; set; }

    // Called with the generation through which receipts are removed, before they are; a failure removes none.
    public Func<long, CancellationToken, Task>? Removing { get; set; }

    // Decides each confirmation of the leadership: true leads, false lost the store for good, an
    // exception is an attempt that failed. Without it the session leads. Every call is counted.
    public Func<CancellationToken, Task<bool>>? Confirming { get; set; }
    public int Confirmations { get; private set; }

    public LatticeDatabaseOptions Options(LatticeSchema? schema = null, TimeSpan? timeout = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = this,
        Schema = schema,
        OpenTimeout = timeout ?? TestWait.Bound,
    };

    // A master of this store whose close leaves its changes in the journal: no checkpoint runs, not even
    // at its close, so that a reopen replays every entry.
    public async Task<EngineDatabase> OpenJournalOnlyAsync(LatticeSchema? schema)
    {
        var master = EngineDatabase.Create(Options(schema), new EngineTestInputs { DisableBackgroundMaintenance = true });
        await master.OpenAsync().AsTask().WaitAsync(TestWait.Bound);
        return master;
    }

    // The store as a standby holds it that received everything up to this call and nothing later: a store of its own,
    // without the hooks of this one, for a master that opens it once this one has gone on. The test takes it between
    // calls or while a hook holds the engine.
    public ControlledProvider Copy()
    {
        lock (_gate)
        {
            var copy = new ControlledProvider { Saved = _catalog };
            Give(copy);
            return copy;
        }
    }

    // The store fails over to the standby (Copy) while its master lives: it holds what the standby received.
    public void FailOverTo(ControlledProvider standby)
    {
        lock (_gate)
        {
            standby.Give(this);
        }
    }

    private void Give(ControlledProvider target)
    {
        target._head = _head;
        target._held = _held;
        target.Journal.Clear();
        target.Journal.AddRange(Journal);
        target.Receipts.Clear();
        foreach (var (id, receipt) in Receipts)
        {
            target.Receipts.Add(id, receipt);
        }

        target.Base.Clear();
        foreach (var (key, row) in Base)
        {
            target.Base.Add(key, row);
        }
    }

    // Under the gate: the store holds everything this session saw confirmed (ILatticePersistenceSession).
    private bool HoldsConfirmed => _held.Commits >= _confirmed.Commits && _held.Base >= _confirmed.Base;

    // Under the gate, as a save or a move reaches the store.
    private void ReachBase(long call, CancellationToken cancellationToken, bool behindALaterCall = false)
    {
        if (!TakesLateBaseCalls)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (call != _lastBaseCall && !behindALaterCall)
        {
            throw new IOException("The store gave the base to a later call before this one arrived.");
        }
    }

    // Under the gate, at each transaction of the base.
    private void CountBase()
    {
        if (!HoldsConfirmed)
        {
            throw new LatticeException(LatticeErrorEnum.LeadershipLost, "The store lost what this session saw confirmed.");
        }

        _held.Base++;
    }

    // At the answer to a save or a move. One that was given up changes nothing the session has seen confirmed.
    private void ConfirmBase(long call, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (call == _lastBaseCall && !cancellationToken.IsCancellationRequested)
            {
                _confirmed.Base = _held.Base;
            }
        }
    }

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken)
    {
        OpenCalls++;
        Candidate = initialCatalog?.ToArray();
        if (Acquiring is not null)
        {
            await Acquiring(cancellationToken);
        }

        Released = false;
        var stored = _catalog ?? Saved;

        // A refusal of the check releases the store and gives no session.
        if (stored is not null)
        {
            try
            {
                checkCatalog(stored);
            }
            catch
            {
                Released = true;
                throw;
            }
        }

        _catalog = stored ?? Candidate;
        var head = Head;
        Head = head with { Leaderships = LineAfterOpen(head, leadershipNonce) };
        HeadAtOpen = GivenHead?.Invoke(Head) ?? Head;
        lock (_gate)
        {
            _confirmed = _held;
            _decided = _lastCall;
            _busy = false;
            _lastBaseCall++;
            _baseBusy = false;
        }

        BaseImagesRead = 0;
        JournalEntriesRead = 0;
        return this;
    }

    public async ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        Action reportProgress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var call = Enter(cancellationToken);
        try
        {
            // Counted before the checks: the engine takes a failed one for an unknown outcome and may recover from it.
            var group = decisions.ToArray();
            var ids = group.Select(decision => decision.Admission.OperationId).ToArray();
            if (ids.Length == 0)
            {
                StateCommits++;
            }
            else
            {
                Commits.Add(ids);
            }

            var head = Head;
            Calls.Add((StoreCallEnum.Commit, ids));
            CameOutOfSequence |= head.Sequence != expectedSequence;
            Assert.Equal(head.Sequence, expectedSequence);
            Assert.True(lastRootId >= head.LastRootId);
            Assert.False(admissionState.IsEmpty);
            var state = admissionState.ToArray();
            Assert.Equal(ids.Length, ids.Distinct().Count());

            CommitProgress = reportProgress;
            Lent = (admissionState, decisions);
            if (Committing is not null)
            {
                await Committing(cancellationToken);
            }

            var sequence = expectedSequence;
            var entries = new List<LatticeJournalEntry>();
            lock (_gate)
            {
                if (call <= _decided)
                {
                    throw new IOException("The connection of this commit had ended before the store gave the leadership to a later call.");
                }

                if (ids.Any(Receipts.ContainsKey))
                {
                    throw new LatticeException(LatticeErrorEnum.Unavailable, "An operation of the group already has a receipt.");
                }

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
                        entries.Add(new(sequence, admission.OperationId, new ReadOnlySequence<byte>(effects.ToArray())));
                    }

                    var owned = admission with { Fingerprint = admission.Fingerprint.ToArray() };
                    Receipts.Add(admission.OperationId, new(owned, receipt, position, decision.Outcome.ToArray()));
                }

                if (sequence == expectedSequence)
                {
                    Assert.Equal(head.LastRootId, lastRootId);
                }

                Journal.AddRange(entries);
                _head = _head with { Sequence = sequence, LastRootId = lastRootId, AdmissionState = state };
                _held.Commits++;
            }

            Committed?.Invoke();
            if (Answering is not null)
            {
                await Answering(cancellationToken);
            }

            lock (_gate)
            {
                // One that was given up changes nothing the session has seen confirmed.
                if (call == _lastCall)
                {
                    _confirmed.Commits++;
                }
            }

            return sequence;
        }
        finally
        {
            Leave(call);
        }
    }

    public async ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> FindReceiptsAsync(
        ReadOnlyMemory<LatticeOperationId> operationIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var call = Enter(cancellationToken);
        try
        {
            var ids = operationIds.ToArray();
            LookupCalls.Add(ids);
            Calls.Add((StoreCallEnum.Lookup, ids));
            if (LookingUp is not null)
            {
                await LookingUp(cancellationToken);
            }

            lock (_gate)
            {
                return [.. ids.Select(id => Receipts.TryGetValue(id, out var receipt) ? receipt : (LatticePersistenceReceipt?)null)];
            }
        }
        finally
        {
            Leave(call);
        }
    }

    // Returns the entries committed before the call, outside the gate of serialized calls, so that a commit
    // on the session completes while the engine reads. The open reads exactly the interval of the head it
    // found; a later read, a checkpoint's, may start anywhere from the base position, below which a store
    // may discard entries. An entry past the head exists only where a test damaged the store, and is
    // returned as that store would return it.
    public async IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
        ulong afterSequence, ulong throughSequence, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var call = EnterBase(cancellationToken);
        try
        {
            List<LatticeJournalEntry> committed;
            ulong baseSequence;
            ulong headSequence;
            lock (_gate)
            {
                committed = [.. Journal];
                baseSequence = _head.BaseSequence;
                headSequence = _head.Sequence;
                if (_opening)
                {
                    Assert.Equal(HeadAtOpen.BaseSequence, afterSequence);
                    Assert.Equal(HeadAtOpen.Sequence, throughSequence);
                    _opening = false;
                }

                Assert.True(throughSequence <= headSequence);
                JournalReads.Add((afterSequence, throughSequence));
            }

            JournalRead = (afterSequence, throughSequence);
            JournalEntriesRead = 0;
            if (afterSequence < baseSequence)
            {
                throw new LatticeException(LatticeErrorEnum.Unavailable, "The journal below the base position is discarded.");
            }

            if (Reading is not null)
            {
                await Reading(cancellationToken);
            }

            foreach (var entry in BorrowedJournal ?? committed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Sequence > afterSequence && (entry.Sequence <= throughSequence || entry.Sequence > headSequence))
                {
                    if (ReadingEntry is not null)
                    {
                        await ReadingEntry(cancellationToken);
                    }

                    JournalEntriesRead++;
                    yield return entry;
                }
            }
        }
        finally
        {
            LeaveBase(call);
        }
    }

    public async IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var call = Enter(cancellationToken);
        try
        {
            await Task.Yield();
            List<SavedRow> rows;
            lock (_gate)
            {
                rows = [.. Base.Values];
                _opening = true;
            }

            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ReadingRow is not null)
                {
                    await ReadingRow(cancellationToken);
                }

                BaseImagesRead++;
                yield return new ReadOnlySequence<byte>(row.Image);
            }
        }
        finally
        {
            Leave(call);
        }
    }

    public async ValueTask SaveBaseAsync(ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots,
        Action reportProgress, CancellationToken cancellationToken)
    {
        var call = EnterBase(cancellationToken);
        try
        {
            LentToSave = (removedRootIds, roots);
            var removed = removedRootIds.ToArray();
            var saved = roots.ToArray().Select(root => root with
            {
                Key = root.Key.ToArray(),
                Image = new ReadOnlySequence<byte>(root.Image.ToArray()),
            }).ToArray();
            Assert.Equal(saved.Length, saved.Select(root => root.RootId).Distinct().Count());
            if (Saving is not null)
            {
                await Saving(Saves.Count, cancellationToken);
            }

            lock (_gate)
            {
                ReachBase(call, cancellationToken);
                CountBase();
                foreach (var (key, row) in Base.ToList())
                {
                    if (removed.Contains(row.RootId))
                    {
                        Base.Remove(key);
                    }
                }

                foreach (var root in saved)
                {
                    Base[(root.TypeId, Convert.ToHexString(root.Key.Span))] = new SavedRow(root.RootId, root.Image.ToArray());
                }

                Saves.Add((removed, saved));
            }

            if (AnsweringSave is not null)
            {
                await AnsweringSave(cancellationToken);
            }

            ConfirmBase(call, cancellationToken);
        }
        finally
        {
            LeaveBase(call);
        }
    }

    public async ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken)
    {
        var call = EnterBase(cancellationToken);
        try
        {
            var owned = state.ToArray();
            if (Moving is not null)
            {
                await Moving(cancellationToken);
            }

            lock (_gate)
            {
                ReachBase(call, cancellationToken, TakesLateMovesBehindASave);
                if (sequence < _head.BaseSequence || sequence > _head.Sequence)
                {
                    throw new LatticeException(LatticeErrorEnum.Unavailable, "The base position cannot move there.");
                }

                CountBase();
                _head = _head with { BaseSequence = sequence, BaseState = owned };
                Moves.Add(sequence);
            }

            Moved?.Invoke();
            if (AnsweringMove is not null)
            {
                await AnsweringMove(cancellationToken);
            }

            ConfirmBase(call, cancellationToken);
        }
        finally
        {
            LeaveBase(call);
        }
    }

    public async ValueTask<int> RemoveReceiptsAsync(long throughGeneration, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var call = Enter(cancellationToken);
        try
        {
            Calls.Add((StoreCallEnum.Removal, []));
            if (Removing is not null)
            {
                await Removing(throughGeneration, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var removed = Receipts.Keys.Where(id => id.Generation <= throughGeneration).Take(limit).ToList();
                foreach (var id in removed)
                {
                    Receipts.Remove(id);
                }

                return removed.Count;
            }
        }
        finally
        {
            Leave(call);
        }
    }

    public async ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var call = Enter(cancellationToken);
        try
        {
            Confirmations++;
            if (Confirming is not null && !await Confirming(cancellationToken))
            {
                return false;
            }

            lock (_gate)
            {
                if (!HoldsConfirmed)
                {
                    return false;
                }

                _decided = Math.Max(_decided, call);

                // A commit whose reply was lost is settled now. A confirmation that was given up settles nothing.
                if (call == _lastCall)
                {
                    _confirmed.Commits = _held.Commits;
                }

                return true;
            }
        }
        finally
        {
            Leave(call);
        }
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken)
    {
        var call = Enter(cancellationToken);
        CloseCalls++;
        CancelledAtClose = cancellationToken.IsCancellationRequested;
        try
        {
            lock (_gate)
            {
                ExpectNoBaseCall("The session was closed");
            }

            if (Releasing is not null)
            {
                await Releasing(cancellationToken);
            }
        }
        finally
        {
            Released = true;
            Leave(call);
        }
    }

    // The effects of the journal entry at the position.
    public ReadOnlySequence<byte> EffectsAt(ulong position) => Journal.Single(entry => entry.Sequence == position).Effects;

    // The row of a key, by the bytes the engine gave for it.
    public SavedRow? RowOf(int typeId, ReadOnlySpan<byte> key)
    {
        lock (_gate)
        {
            return Base.TryGetValue((typeId, Convert.ToHexString(key)), out var row) ? row : null;
        }
    }

    // The line with the leadership of this open: the next number with the nonce in its low half, in the place of an entry
    // with the same start, and the last 1,000 of them.
    private static LatticePersistenceLeadership[] LineAfterOpen(in LatticePersistenceHead head, uint nonce)
    {
        var start = head.Sequence;
        var line = head.Leaderships.ToArray();
        var place = line.Length == 0 ? 1 : (line[^1].Number >> 32) + 1;

        return [.. line.Where(entry => entry.StartSequence != start).Append(new((place << 32) | nonce, start)).TakeLast(1_000)];
    }

    // Returns the number of the call.
    private long Enter(CancellationToken cancellationToken)
    {
        Assert.False(Released);
        lock (_gate)
        {
            if (_busy && !_lastToken.IsCancellationRequested)
            {
                CalledBesideAnother = true;
                Assert.Fail("A call to the session was made beside one whose token had not fired.");
            }

            _busy = true;
            _lastToken = cancellationToken;
            _callsOut++;
            return ++_lastCall;
        }
    }

    private void Leave(long call)
    {
        lock (_gate)
        {
            _callsOut--;
            _busy &= call != _lastCall;
        }
    }

    // Returns the number of the call for the base.
    private long EnterBase(CancellationToken cancellationToken)
    {
        Assert.False(Released);
        lock (_gate)
        {
            ExpectNoBaseCall("A call for the base was made");
            _baseBusy = true;
            _lastBaseToken = cancellationToken;
            _baseCallsOut++;
            return ++_lastBaseCall;
        }
    }

    private void LeaveBase(long call)
    {
        lock (_gate)
        {
            _baseCallsOut--;
            if (call == _lastBaseCall)
            {
                _baseBusy = false;
                _lastBaseToken = default;
            }
        }
    }

    // Under the gate: the last call for the base has returned, or its token has fired.
    private void ExpectNoBaseCall(string what)
    {
        if (_baseBusy && !_lastBaseToken.IsCancellationRequested)
        {
            CalledBesideAnother = true;
            Assert.Fail($"{what} beside a call for the base whose token had not fired.");
        }
    }

    internal sealed record SavedRow(long RootId, byte[] Image);
}
