using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Protection;

namespace Moltaro.Lattice.Engine.Entities;

// One enumeration of one entity type between two of its steps: where it stands in the table of Version of the
// primary index, the keys it has returned (ReturnedKeys) and what it has spent of the read limits (ReadLimits);
// EntityTable.TryReadNext reads it and moves it on. Managed memory of the enumeration alone, it holds nothing of the
// engine between two steps but the protection of its load, by which a step finds that the load has ended. A lifetime
// numbered above Mark was inserted after the pass began and is skipped (docs/design/arena-protocol.md, "An enumeration").
internal sealed class EntityPass
{
    private readonly string _entityName;

    private ReadLimits _limits;

    // Where the step that staged its entity leaves the pass once that entity is built (Commit).
    private long _stagedPosition;

    private int _stagedVersion;

    public EntityPass(string entityName, ReadEpochs epochs, ReturnedKeys returned, ReadSettings settings, long mark)
    {
        _entityName = entityName;
        Epochs = epochs;
        Returned = returned;
        _limits = new ReadLimits(settings);
        Mark = mark;
    }

    // The protection of the load the pass began in, through which each of its rounds enters: it refuses every round once
    // that load has ended, whichever load the table of the round belongs to.
    public ReadEpochs Epochs { get; }

    public ReturnedKeys Returned { get; }

    public long Mark { get; }

    // The next word of the table of Version to look at. A new pass stands at the start of the first
    // table of the index, of version 0; if the index has grown since, its first step finds another
    // version and starts from the start all the same.
    public long Position { get; private set; }

    public int Version { get; private set; }

    public bool LimitsMemory => _limits.LimitsMemory;

    // The start of a step, for its time: a timestamp, or 0 when there is no time limit.
    public long StartStep() => _limits.StartStep();

    // The look of a round of the step that started at the timestamp (ReadLimits.FailureOfRound): a
    // failure the pass kept and the time limit; on a failure of a limit the pass lets its keys go.
    // Inlined into the step of an enumeration, whose inline budget left it out of line: a call for every round
    // (JIT listing of EntityTable.TryReadNext).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CheckRound(long started)
    {
        if (_limits.FailureOfRound(started, _entityName, null) is { } failure)
        {
            Returned.Clear();

            throw failure;
        }
    }

    // The look at the memory (ReadLimits.FailureOfMemory): whether the keys would take more
    // bytes than the memory limit; on a failure of the limit the pass lets its keys go.
    public void CheckMemory(long bytes)
    {
        if (_limits.FailureOfMemory(bytes, _entityName, null) is { } failure)
        {
            Returned.Clear();

            throw failure;
        }
    }

    // Adds the time of the step that started at the timestamp.
    public void EndStep(long started) => _limits.EndStep(started);

    // A step found its entity at the word before the position, in the table of the version, and staged
    // its key.
    public void Stage(long position, int version)
    {
        _stagedPosition = position;
        _stagedVersion = version;
    }

    // The entity the last step staged was built and is returned: the pass moves past it and remembers
    // its key.
    public void Commit()
    {
        Position = _stagedPosition;
        Version = _stagedVersion;
        Returned.Commit();
    }
}
