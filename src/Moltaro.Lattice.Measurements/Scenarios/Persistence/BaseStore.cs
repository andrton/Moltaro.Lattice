using System.Buffers;
using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes.Journaling;
using Moltaro.Lattice.Measurements.Fixture;

namespace Moltaro.Lattice.Measurements.Scenarios.Persistence;

// A durable store in memory for the scenarios that time a Durable master without a database. It keeps a base and no
// journal: it acknowledges a commit at once and drops its effects, so a master opens what the close of the one before it
// saved.
internal sealed class BaseStore : ILatticePersistenceProvider, ILatticePersistenceSession
{
    // The most leaderships a store keeps (LatticePersistenceHead.Leaderships).
    private const int LongestLine = 1_000;

    private const ulong NonceSeed = 34;

    // The images of the saved roots, by their stored root ID.
    private readonly Dictionary<long, byte[]> _rows = [];

    // The leaderships that wrote something, each with its number and the sequence after which it wrote.
    private readonly List<(long Number, ulong Start)> _leaderships = [];

    private byte[]? _catalog;

    private ulong _sequence;

    private long _lastRootId;

    private byte[] _admissionState = [];

    private ulong _baseSequence;

    private byte[] _baseState = [];

    public ReadOnlyMemory<byte> Catalog => _catalog;

    public LatticePersistenceHead HeadAtOpen { get; private set; }

    // This store as if so many masters had written it one after the other, each an equal share of its writes: the line of
    // their leaderships, and in the header of every row the mark of the one that made its last mutation (SavedRow). One
    // open of it reads what that many opens would have left.
    public BaseStore WrittenBy(int masters)
    {
        var store = new BaseStore
        {
            _catalog = _catalog,
            _sequence = _sequence,
            _lastRootId = _lastRootId,
            _admissionState = _admissionState,
            _baseSequence = _baseSequence,
            _baseState = _baseState,
        };
        var random = new FixtureRandom(NonceSeed);

        for (var place = 0; place < masters; place++)
        {
            store._leaderships.Add((((long)(place + 1) << 32) | (uint)random.Next(), _sequence * (ulong)place / (ulong)masters));
        }

        foreach (var (rootId, row) in _rows)
        {
            SavedRow.Read(new ReadOnlySequence<byte>(row), out var typeId, out _, out var lastMutation, out _);

            var writer = store._leaderships.FindLast(leadership => leadership.Start < lastMutation);
            var marked = row.ToArray();
            var digest = marked.Length - SavedRow.DigestSize;

            SavedRow.WriteHeader(marked, typeId, rootId, lastMutation, (uint)writer.Number);
            Journal.Digest(new ReadOnlySequence<byte>(marked, 0, digest), marked.AsSpan(digest));
            store._rows.Add(rootId, marked);
        }

        return store;
    }

    public ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken)
    {
        if (_catalog is not null)
        {
            checkCatalog(_catalog);
        }

        _catalog ??= initialCatalog!.Value.ToArray();

        var last = _leaderships.Count == 0 ? 0 : _leaderships[^1].Number >> 32;

        _leaderships.RemoveAll(leadership => leadership.Start == _sequence);
        _leaderships.Add((((last + 1) << 32) | leadershipNonce, _sequence));
        _leaderships.RemoveRange(0, Math.Max(0, _leaderships.Count - LongestLine));

        LatticePersistenceLeadership[] line = [.. _leaderships.Select(leadership => new LatticePersistenceLeadership(leadership.Number, leadership.Start))];

        HeadAtOpen = new LatticePersistenceHead(_sequence, _lastRootId, _admissionState, line, _baseSequence, _baseState);

        return ValueTask.FromResult<ILatticePersistenceSession>(this);
    }

    public ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        Action reportProgress,
        CancellationToken cancellationToken)
    {
        foreach (var decision in decisions.Span)
        {
            if (decision.Effects is not null)
            {
                _sequence++;
            }
        }

        _lastRootId = lastRootId;
        _admissionState = admissionState.ToArray();

        return ValueTask.FromResult(_sequence);
    }

    // No scenario repeats a write.
    public ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> FindReceiptsAsync(
        ReadOnlyMemory<LatticeOperationId> operationIds, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<LatticePersistenceReceipt?>>(new LatticePersistenceReceipt?[operationIds.Length]);

    public IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(ulong afterSequence, ulong throughSequence, CancellationToken cancellationToken) =>
        afterSequence == throughSequence
            ? AsyncEnumerable.Empty<LatticeJournalEntry>()
            : throw new InvalidOperationException("This store keeps no journal, and the close of the last master did not complete the base.");

    public IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync(CancellationToken cancellationToken) =>
        _rows.Values.Select(row => new ReadOnlySequence<byte>(row)).ToAsyncEnumerable();

    public ValueTask SaveBaseAsync(ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots, Action reportProgress, CancellationToken cancellationToken)
    {
        foreach (var rootId in removedRootIds.Span)
        {
            _rows.Remove(rootId);
        }

        foreach (var root in roots.Span)
        {
            _rows[root.RootId] = root.Image.ToArray();
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken)
    {
        _baseSequence = sequence;
        _baseState = state.ToArray();

        return ValueTask.CompletedTask;
    }

    public ValueTask<int> RemoveReceiptsAsync(long throughGeneration, int limit, CancellationToken cancellationToken) => ValueTask.FromResult(0);

    public ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

    public ValueTask CloseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
