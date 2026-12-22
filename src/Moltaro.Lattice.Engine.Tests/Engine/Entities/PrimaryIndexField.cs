using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Entities;

// The primary index of an entity table, through its field: where the field lies, and what the index holds.
internal static class PrimaryIndexField
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_index")]
    public static extern ref PrimaryIndex Of(EntityTable table);
}
