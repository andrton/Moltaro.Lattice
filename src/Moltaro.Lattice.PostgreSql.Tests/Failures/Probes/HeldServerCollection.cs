namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// The test collection of the tests that hold the whole server (HeldFlush). They run alone, after the tests that run in
// parallel: another test may give a statement less time than the server is held.
[CollectionDefinition(DisableParallelization = true)]
public sealed class HeldServerCollection;
