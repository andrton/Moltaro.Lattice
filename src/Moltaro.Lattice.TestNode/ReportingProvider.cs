using Moltaro.Lattice.PostgreSql;

namespace Moltaro.Lattice.TestNode;

// The public database API exposes a position and schema. Capture the exact catalog
// given to the engine during that same open, including its database identity.
internal sealed class ReportingProvider(string connectionString, string store) : ILatticePersistenceProvider
{
    public byte[] Catalog { get; private set; } = null!;

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, CancellationToken cancellationToken)
    {
        var provider = new LatticePostgreSqlProvider(connectionString, store);
        var session = await provider.OpenAsync(initialCatalog, cancellationToken);
        Catalog = session.Catalog.ToArray();
        return session;
    }
}
