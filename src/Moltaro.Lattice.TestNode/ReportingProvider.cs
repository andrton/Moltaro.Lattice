using System.Text.Json;
using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.TestNode;

// The public database API exposes a position and schema. Capture the exact catalog
// given to the engine during that same open, including its database identity.
internal sealed class ReportingProvider(string connectionString, string store, bool interrupt) : ILatticePersistenceProvider
{
    public byte[] Catalog { get; private set; } = null!;

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken)
    {
        var provider = new LatticePostgreSqlProvider(connectionString, store);
        var session = await provider.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken);
        Catalog = session.Catalog.ToArray();
        if (interrupt)
        {
            // Initialization has committed, but the engine has not yet received the session.
            // The parent kills this process here. Never release it into Ready on a timeout.
            try
            {
                Console.WriteLine(JsonSerializer.Serialize(Catalog));
                await Task.Delay(TestWait.Bound, cancellationToken);
                throw new TimeoutException("The parent did not interrupt initialization.");
            }
            finally
            {
                await session.CloseAsync(cancellationToken);
            }
        }

        return session;
    }
}
