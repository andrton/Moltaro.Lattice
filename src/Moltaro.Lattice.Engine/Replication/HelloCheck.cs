using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Replication;

// What a master and a child require of each other's Hello before any data is sent: that they go together, not who they are,
// since it authenticates nobody. The first check that fails gives the reason. Their order, and why, is in
// docs/design/milestone-1-engine-contract.md, "Replication transport and initial loading".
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

        if (child.SchemaFingerprint != default && child.SchemaFingerprint != master.SchemaFingerprint)
        {
            return RefuseReasonEnum.Schema;
        }

        if (child.HoldsDatabase)
        {
            if (child.DatabaseId != master.DatabaseId)
            {
                return RefuseReasonEnum.Database;
            }

            if (child.History != master.History)
            {
                return RefuseReasonEnum.History;
            }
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
