namespace Moltaro.Lattice.TestSupport.Options;

// What the options of every master and child of the tests share, the measurement program and the test node
// included. A test that needs a second database names it itself.
internal static class TestOptions
{
    // The LatticeDatabaseOptions.DatabaseName of the database of the tests, on its master and every child.
    public const string DatabaseName = "orders";
}
