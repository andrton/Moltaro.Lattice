namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// The tests of the shared pair change what the whole first server waits for, so they run one after another.
[CollectionDefinition]
public sealed class SharedPairCollection : ICollectionFixture<SharedPair>;
