namespace Moltaro.Lattice.TestNode;

// The advisory lock that the child processes take and the tests that start them ask for.
internal static class NodeLock
{
    public const string Name = "warehouse:1";
}
