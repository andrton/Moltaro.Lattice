namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// One server for the tests that need TLS, each with a store of its own.
[CollectionDefinition]
public sealed class EncryptedServerCollection : ICollectionFixture<EncryptedServer>;
