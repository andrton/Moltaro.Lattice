using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Replication;

// The body of Hello and of HelloReply: what a node is and what it holds. HelloCheck says what a master and a child
// require of each other, and docs/design/milestone-1-engine-contract.md, "Replication transport and initial loading",
// what each field is. A child names itself by a random number drawn at its open, and one that comes back says the
// leadership and the sequence of the last transaction it has applied; a master sends neither, and its leaderships instead.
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
    LeadershipLine Leaderships,
    Guid Instance = default,
    long Leadership = 0,
    ulong Sequence = 0)
{
    // Whether the sender holds a database. A child that asks for a load holds none: it sends an empty identity and history
    // zero, and at its open an empty fingerprint, since it has no schema before it loads one.
    public bool HoldsDatabase => DatabaseId != Guid.Empty;
}
