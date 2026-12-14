using System.Threading.Channels;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Measurements.Scenarios.Writes;

// A persistence step shared by engine tests and measurements. Only one group can be
// in flight per coordinator. The lock protects the sequence, log and current hold.
// Complete outside this lock because inline completion may dispatch the next group
// under the write lock. Tests record every commit and can release held groups one
// at a time. Measurements leave recording off so loading the fixture and immediate
// commits allocate no history. A held commit never times itself out.
internal sealed class HeldPersistence : IPersistence
{
    private readonly Lock _lock = new();

    private readonly Channel<HeldCommit> _arrived = Channel.CreateUnbounded<HeldCommit>();

    private readonly List<HeldCommit> _commits = [];

    private readonly bool _inline;
    private readonly bool _record;
    private HeldCommit? _held;

    private ulong _next = 1;

    private bool _holding;

    // A storage that holds every commit from the start, or one that completes every commit at once
    // until Hold is called; inline, a held commit completes on the thread that releases it.
    public HeldPersistence(bool holding = true, bool inline = false, bool record = true)
    {
        _holding = holding;
        _inline = inline;
        _record = record;
    }

    // The lifetime test watches the record without keeping it alive through the commit log.
    public WeakReference? WatchFirstWrite { get; init; }

    // Every call so far, in the order of the calls.
    public IReadOnlyList<HeldCommit> Commits
    {
        get
        {
            lock (_lock)
            {
                return [.. _commits];
            }
        }
    }

    public int Held
    {
        get
        {
            lock (_lock)
            {
                return _held is { Released.IsCompleted: false } ? 1 : 0;
            }
        }
    }

    public ValueTask<CommitOutcome> CommitAsync(CommitGroup group, CancellationToken cancellationToken)
    {
        HeldCommit commit;
        lock (_lock)
        {
            var first = _next;
            _next += (ulong)group.Writes.Count;
            if (!_record && !_holding)
            {
                return new ValueTask<CommitOutcome>(new CommitOutcome(first));
            }

            commit = new HeldCommit([.. group.Writes.Select(write => write.EncodedSize)], first, _inline);
            if (WatchFirstWrite is { } watch)
            {
                watch.Target = group.Writes[0];
            }

            if (_record)
            {
                _commits.Add(commit);
            }

            if (_holding)
            {
                _held = commit;
                if (_record)
                {
                    _arrived.Writer.TryWrite(commit);
                }

                return AfterReleaseAsync(commit);
            }
        }

        commit.Release();
        return new ValueTask<CommitOutcome>(new CommitOutcome(commit.FirstSequence));
    }

    private static async ValueTask<CommitOutcome> AfterReleaseAsync(HeldCommit commit)
    {
        await commit.Released.ConfigureAwait(false);
        return new CommitOutcome(commit.FirstSequence);
    }

    // From now on every commit waits until the test releases it.
    public void Hold()
    {
        lock (_lock)
        {
            _holding = true;
        }
    }

    // Releases every commit held now, and from now on every commit completes at once.
    public void ReleaseAll()
    {
        HeldCommit? held;
        lock (_lock)
        {
            _holding = false;
            held = _held;
            _held = null;
        }

        held?.Release();
    }

    // The next commit the storage holds after the last one this returned, within the bound.
    public async Task<HeldCommit> NextAsync() =>
        await _arrived.Reader.ReadAsync().AsTask().WaitAsync(Bound);
}
