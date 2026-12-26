using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Sets;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine;

// What an open instance is made of (EngineDatabase): the data of its load, and what lives as long as the
// instance and reaches that data. Published as one field, which the close clears once it has freed the arena:
// a member reads the field once and finds every part, or none, and then reports ObjectDisposedException. The
// two dictionaries are filled by EngineDatabase.BuildInstance and only read afterwards. The network is made at
// moments of its own and kept beside them.
internal sealed class OpenInstance
{
    private volatile DatabaseParts? _parts;

    private volatile PositionClock _clock;

    // For the first load.
    public OpenInstance(DatabaseParts parts)
    {
        Schema = parts.Schema;
        _parts = parts;
        _clock = parts.Clock;
    }

    // The same for every load.
    public LatticeSchema Schema { get; }

    // The load whose memory stands and that the close has to free. Null on a child that loads again, from the moment its old
    // load has been freed until the next one is whole. Not null while the instance is Ready.
    public DatabaseParts? Parts => _parts;

    // Where a wait for a position begins: the clock of the load, or of the next one from the moment that begins.
    public PositionClock Clock => _clock;

    // On a child: where its writes go, to its master; null on a master.
    public required Forwarder? Forwarder { get; init; }

    public required Dictionary<LatticeEntityType, SetOperations> Operations { get; init; }

    public required Dictionary<LatticeEntityType, RecordSet> RecordSets { get; init; }

    // The old load goes, or has gone, and the next one is that of this clock, with which every wait goes on.
    public void GoOnWith(PositionClock next)
    {
        var before = _clock;

        _clock = next;
        Forwarder!.Clock = next;
        before.ContinueWith(next);
    }

    // Its memory has been freed, and nothing takes its place yet.
    public void LetGo() => _parts = null;

    // The next load, once it is whole and before the lifecycle says that it is served.
    public void Serve(DatabaseParts parts)
    {
        foreach (var table in parts.Tables.InSchemaOrder)
        {
            Operations[table.EntityType].Serve(table);
        }

        _parts = parts;
    }

    // The sets of classes, made once for each class and shared. One lock, because the default is one for each
    // processor, which the headroom does not cover (Headroom); a set is added once and reads take no lock. The
    // capacity is the default of ConcurrentDictionary.
    public ConcurrentDictionary<Type, object> ClassSets { get; } = new(concurrencyLevel: 1, capacity: 31);
}
