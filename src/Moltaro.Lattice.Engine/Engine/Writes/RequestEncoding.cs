using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Writes;

internal static class RequestEncoding
{
    public static byte[] Fingerprint(LatticeFingerprint schema, EntityTable table, WriteKindEnum kind, in EntityKey key,
        object?[]? values, UpdateInput? update, LatticeRevision? expectedRevision, byte[]? keyWidths) =>
        throw new NotSupportedException("The engine does not yet fingerprint write requests.");
}
