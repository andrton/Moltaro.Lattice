using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Child.Forwarding;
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
    public required DatabaseParts Parts { get; init; }

    // On a child: where its writes go, to its master; null on a master.
    public required Forwarder? Forwarder { get; init; }

    public required Dictionary<LatticeEntityType, SetOperations> Operations { get; init; }

    public required Dictionary<LatticeEntityType, RecordSet> RecordSets { get; init; }

    // The sets of classes, made once for each class and shared. One lock, because the default is one for each
    // processor, which the headroom does not cover (Headroom); a set is added once and reads take no lock. The
    // capacity is the default of ConcurrentDictionary.
    public ConcurrentDictionary<Type, object> ClassSets { get; } = new(concurrencyLevel: 1, capacity: 31);
}
