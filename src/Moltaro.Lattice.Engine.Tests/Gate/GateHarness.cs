namespace Moltaro.Lattice.Engine.Tests.Gate;

// What the tests of the harness of the memory gate share: the seed of the samples they draw.
internal static class GateHarness
{
    // The seed of every read mix these tests draw; any seed would do, one keeps failures reproducible.
    public const ulong Seed = 2025;
}
