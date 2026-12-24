using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Replication;

// The body of Hello and of HelloReply: what a node is and what it holds. An empty child sends an empty database identity,
// history zero and an empty schema fingerprint: it has no schema before it loads one. Both name their database, which
// is configured, so a child has its name before it holds anything. WireFormat,
// LayoutFormat and CaseTableVersion are those of the sender (Protocol, Schema.CaseTable); HelloCheck says
// what a master and a child require of each other. Each asks the other for a Heartbeat whenever it has sent nothing for
// the interval, a third of its own PeerSilenceTimeout. A master gives its leaderships with its reply, and a child none; null
// is what a reader makes of entries that are no line.
internal readonly record struct HelloBody(
    Guid DatabaseId,
    ulong History,
    LatticeFingerprint SchemaFingerprint,
    int WireFormat,
    int LayoutFormat,
    int CaseTableVersion,
    LatticeRoleEnum Role,
    int HeartbeatIntervalMilliseconds,
    string DatabaseName,
    LeadershipLine? Leaderships);
