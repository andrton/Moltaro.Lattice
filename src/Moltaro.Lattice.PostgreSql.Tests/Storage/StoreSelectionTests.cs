using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

public sealed class StoreSelectionTests
{
    // A valid selector must be constructible even with no server to answer.
    private const string ConnectionString = "Host=unreachable.invalid";

    [Theory(Skip = PersistenceSkip.Pending)]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("invalid connection string")]
    [InlineData("Host=localhost;Port=not-a-number")]
    public void The_connection_string_must_be_present_and_well_formed(string? connectionString)
    {
        Assert.ThrowsAny<ArgumentException>(() => new LatticePostgreSqlProvider(connectionString!, "inventory"));
    }

    [Theory(Skip = PersistenceSkip.Pending)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    [InlineData("inventory\0suffix")]
    [InlineData("public")]
    [InlineData("information_schema")]
    [InlineData("pg_catalog")]
    [InlineData("pg_temp")]
    [InlineData("pg_future")]
    public void The_schema_name_must_be_a_valid_dedicated_namespace(string? name)
    {
        Assert.ThrowsAny<ArgumentException>(() => new LatticePostgreSqlProvider(ConnectionString, name!));
    }

    [Fact(Skip = PersistenceSkip.Pending)]
    public void Invalid_unicode_cannot_alias_a_schema_containing_the_replacement_character()
    {
        Assert.ThrowsAny<ArgumentException>(() => new LatticePostgreSqlProvider(ConnectionString, "a\ud800"));
    }

    [Fact(Skip = PersistenceSkip.Pending)]
    public void The_identifier_limit_is_in_utf8_bytes_and_never_truncates_a_name()
    {
        var prefix = new string('é', 31);
        _ = new LatticePostgreSqlProvider(ConnectionString, prefix);
        _ = new LatticePostgreSqlProvider(ConnectionString, prefix + "x");
        Assert.ThrowsAny<ArgumentException>(() => new LatticePostgreSqlProvider(ConnectionString, prefix + "xy"));
        Assert.ThrowsAny<ArgumentException>(() => new LatticePostgreSqlProvider(ConnectionString, new string('x', 64)));
    }
}
