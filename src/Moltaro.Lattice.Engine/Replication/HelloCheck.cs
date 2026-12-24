using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Replication;

// What a master and a child require of each other's Hello before any data is sent. The handshake checks compatibility, not
// identity: it authenticates nobody (milestone contract, "Replication transport and initial loading").
//
// The checks, in this order, the first that fails giving the reason:
// - Format: the wire format, the layout format with its byte order, and the version of the case table
//   are this node's. Two nodes whose case tables differ would hold different keys equal; two whose
//   layouts or byte orders differ would read each other's roots wrongly. They are compared for equality
//   only; nothing is converted. A name outside the rule of LatticeDatabaseOptions.DatabaseName is no name a node
//   of this format sends.
// - Name, on the master: a Hello whose name differs is not refused but answered with the HelloReply alone, before
//   the checks below, so that a child of another database learns that the name differs, whatever it holds. The
//   child compares the names after them and ends its open with both in the message (Engine.Child.MasterLink).
// - Role: a master accepts only a child, and a child only a master.
// - Database, History, Schema: a child that holds nothing sends an empty identity, history zero and an
//   empty fingerprint, and holds no data of another database; a child that holds a database has to hold
//   the master's, in the master's history, with the master's schema. Every child opens empty, since the
//   engine does not reconnect or reload yet, so a refusal for these comes only from a Hello a test makes.
//   A child requires of its master that it names a database, a history and a schema, and that its leaderships are a line
//   (LeadershipLine).
internal static class HelloCheck
{
    // The Hello of a node of this process: its identity and what it holds, with the formats of this
    // process.
    public static HelloBody Of(Guid databaseId, ulong history, LatticeFingerprint schemaFingerprint, LatticeRoleEnum role,
        int heartbeatIntervalMilliseconds, string databaseName, LeadershipLine leaderships) =>
        new(databaseId, history, schemaFingerprint, Protocol.WireFormat, Protocol.LayoutFormat, CaseTable.Version, role, heartbeatIntervalMilliseconds,
            databaseName, leaderships);

    // Why the master whose Hello is given refuses the peer, or null when it accepts it or when the peer names another
    // database, which otherName says: the master answers such a peer with its HelloReply alone.
    public static RefuseReasonEnum? RefusalOfChild(in HelloBody master, in HelloBody child, out bool otherName)
    {
        otherName = false;

        if (!SameFormats(master, child) || !LatticeDatabaseOptions.IsDatabaseName(child.DatabaseName))
        {
            return RefuseReasonEnum.Format;
        }

        if (child.DatabaseName != master.DatabaseName)
        {
            otherName = true;

            return null;
        }

        if (child.Role != LatticeRoleEnum.Child)
        {
            return RefuseReasonEnum.Role;
        }

        if (child.DatabaseId != Guid.Empty && child.DatabaseId != master.DatabaseId)
        {
            return RefuseReasonEnum.Database;
        }

        if (child.History != 0 && child.History != master.History)
        {
            return RefuseReasonEnum.History;
        }

        if (child.SchemaFingerprint != default && child.SchemaFingerprint != master.SchemaFingerprint)
        {
            return RefuseReasonEnum.Schema;
        }

        // Checked last so that a malformed request cannot hide a prior refusal.
        if (!AsksForHeartbeats(child))
        {
            return RefuseReasonEnum.Format;
        }

        return null;
    }

    // Why the child whose Hello is given cannot load from the peer that replied, for the message of its
    // failed open, or null when it can.
    public static string? RefusalOfMaster(in HelloBody child, in HelloBody master)
    {
        if (!SameFormats(child, master))
        {
            return $"The master speaks the wire format {master.WireFormat}, stores roots in the layout format 0x{master.LayoutFormat:X8} and compares text by the case table {master.CaseTableVersion}; this child speaks {child.WireFormat}, 0x{child.LayoutFormat:X8} and {child.CaseTableVersion}.";
        }

        if (master.Role != LatticeRoleEnum.Master)
        {
            return $"The peer at the address of the master replied as {master.Role}, not as a master.";
        }

        if (!LatticeDatabaseOptions.IsDatabaseName(master.DatabaseName))
        {
            return $"The master named its database in its reply by a name outside the rule of {nameof(LatticeDatabaseOptions.DatabaseName)}.";
        }

        if (master.DatabaseId == Guid.Empty || master.History == 0 || master.SchemaFingerprint == default)
        {
            return "The master named no database, history or schema in its reply.";
        }

        if (master.Leaderships is null)
        {
            return $"The master replied with leaderships that are more than {LeadershipLine.Longest} or not each above the one before it.";
        }

        if (!AsksForHeartbeats(master))
        {
            return $"The master asked for a heartbeat every {master.HeartbeatIntervalMilliseconds} ms, which no {nameof(LatticeDatabaseOptions.PeerSilenceTimeout)} gives.";
        }

        return null;
    }

    // A third of a PeerSilenceTimeout, which is three milliseconds at least and a day at most.
    private static bool AsksForHeartbeats(in HelloBody hello) => hello.HeartbeatIntervalMilliseconds is >= 1 and <= 28_800_000;

    private static bool SameFormats(in HelloBody first, in HelloBody second) =>
        first.WireFormat == second.WireFormat && first.LayoutFormat == second.LayoutFormat && first.CaseTableVersion == second.CaseTableVersion;
}
