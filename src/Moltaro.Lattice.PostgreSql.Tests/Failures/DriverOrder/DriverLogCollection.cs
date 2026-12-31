namespace Moltaro.Lattice.PostgreSql.Tests.Failures.DriverOrder;

// The test collection of the tests that listen to the log of Npgsql (RowAtTheEnd), which is one for the process. They run
// alone, so that they hear no other test.
[CollectionDefinition(DisableParallelization = true)]
public sealed class DriverLogCollection;
