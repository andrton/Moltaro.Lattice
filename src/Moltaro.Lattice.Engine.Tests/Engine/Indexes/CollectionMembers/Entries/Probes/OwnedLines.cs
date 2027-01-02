using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries.Probes;

internal static class OwnedLines
{
    // A line as a command takes it, made as ShelfAccess makes those of a record.
    public static LatticeOwnedValue OwnedLineOf(this ShelfAccess access, LatticeSchema schema, ShelfRowLine line) =>
        ((List<LatticeOwnedValue?>)access.ToRecord(schema, new ShelfRow(1) { Lines = [line] })["Lines"]!)[0]!;
}
