using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// The room of an arena in whole blocks, for the tests of the protection that size a memory limit beside
// what they stage.
internal static class ArenaBlocks
{
    // The bytes given, rounded up to whole blocks of Arena.MaxBlockSize.
    public static long WholeBlocks(long bytes) => (bytes + Arena.MaxBlockSize - 1) / Arena.MaxBlockSize * Arena.MaxBlockSize;
}
