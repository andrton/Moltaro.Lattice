namespace Moltaro.Lattice.Engine.Tests.Gate;

// What the tests of the harness of the memory gate share: the one reason for which they are skipped while
// the harness exists only as its contract, and the seed of the samples they draw.
internal static class GateHarness
{
    public const string NotBuilt = "The harness of the memory gate exists as its contract; its implementation follows the review of these tests.";

    // The seed of every read mix these tests draw; any seed would do, one keeps failures reproducible.
    public const ulong Seed = 2025;
}
