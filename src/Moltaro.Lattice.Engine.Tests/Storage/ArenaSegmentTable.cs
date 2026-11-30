using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;

namespace Moltaro.Lattice.Engine.Tests.Storage;

internal static class ArenaSegmentTable
{
    public static ReadOnlySpan<ArenaSegment?> Slots(Arena arena) => arena.Segments;

    public static ArenaSegment? At(Arena arena, uint index) => Slots(arena)[(int)index];
}
