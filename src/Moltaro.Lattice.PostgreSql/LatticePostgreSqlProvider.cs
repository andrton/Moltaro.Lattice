namespace Moltaro.Lattice.PostgreSql;

/// <summary>
/// Selects one Lattice database by its dedicated PostgreSQL schema. Different schemas in
/// the same physical database can have active masters at the same time.
/// </summary>
/// <remarks>
/// The first open creates the schema. Leave it absent until then. An existing schema
/// must contain a complete store, even when the application supplies a Lattice schema.
/// Leadership requires a direct PostgreSQL session for the lifetime of the master.
/// A proxy that pools connections per transaction cannot provide this guarantee.
/// </remarks>
public sealed class LatticePostgreSqlProvider : ILatticePersistenceProvider
{
    /// <summary>
    /// Configures the store without connecting. The name is a single identifier,
    /// preserved exactly, including case, whitespace and punctuation.
    /// </summary>
    /// <param name="connectionString">The Npgsql connection string for the physical database.</param>
    /// <param name="schemaName">The dedicated PostgreSQL schema name, without SQL quoting.</param>
    /// <exception cref="ArgumentException">
    /// An argument is missing or blank, the connection string is malformed or the schema
    /// name contains a null character, is invalid Unicode, exceeds 63 UTF-8 bytes or uses
    /// a reserved namespace (<c>public</c>, <c>information_schema</c> or a <c>pg_</c> prefix).
    /// </exception>
    public LatticePostgreSqlProvider(string connectionString, string schemaName) =>
        throw new NotSupportedException();

    /// <inheritdoc />
    public ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
