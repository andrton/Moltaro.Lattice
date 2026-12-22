namespace Moltaro.Lattice.Engine.Tests.Engine;

// A fixed seed of the hashes of the primary indexes: under it an entry lies in the same place at every run and in
// every database opened with it.
internal static class IndexSeeds
{
    public const ulong Fixed = 0x9E3779B97F4A7C15;
}
