using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// Each provider supplies a fresh store. Here a catalog is an opaque string of bytes.
internal static class ProviderConformance
{
    public static async Task InitializeAndReadBackAsync(ILatticePersistenceProvider provider)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var token = limit.Token;
        var missing = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(null, AnyCatalog.Accepted, token).AsTask());
        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, missing.Error);

        byte[] original = [0, 1, 255, 0];
        var candidate = original.ToArray();
        var session = await provider.OpenAsync(candidate, AnyCatalog.Accepted, token);
        try
        {
            Array.Clear(candidate);
            Assert.Equal(original, session.Catalog.ToArray());
        }
        finally
        {
            await session.CloseAsync(token);
        }

        Assert.Equal(original, await ReadAsync(provider, new byte[] { 42 }, token));
        Assert.Equal(original, await ReadAsync(provider, null, token));
    }

    public static async Task RaceInitializersAsync(ILatticePersistenceProvider provider, string store)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var token = limit.Token;
        var attempts = new[] { TryOpenAsync(1), TryOpenAsync(2) };
        var results = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(10));
        var leader = Assert.Single(results, result => result.Session is not null);
        var refused = Assert.Single(results, result => result.Error is not null);
        try
        {
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error!.Error);
            Assert.Contains(store, refused.Error.Message);
            Assert.Contains("master", refused.Error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(leader.Bytes, leader.Session!.Catalog.ToArray());

            var again = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(null, AnyCatalog.Accepted, token).AsTask())
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(LatticeErrorEnum.Unavailable, again.Error);
            Assert.Contains(store, again.Message);
            Assert.Contains("master", again.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(leader.Bytes, leader.Session.Catalog.ToArray());
        }
        finally
        {
            await leader.Session!.CloseAsync(token);
        }

        Assert.Equal(leader.Bytes, await ReadAsync(provider, null, token));

        async Task<(byte[] Bytes, ILatticePersistenceSession? Session, LatticeException? Error)> TryOpenAsync(byte value)
        {
            byte[] bytes = [value];
            try
            {
                return (bytes, await provider.OpenAsync(bytes, AnyCatalog.Accepted, token), null);
            }
            catch (LatticeException error)
            {
                return (bytes, null, error);
            }
        }
    }

    public static async Task CancelledCloseAsync(ILatticePersistenceProvider provider)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        byte[] catalog = [42];
        var session = await provider.OpenAsync(catalog, AnyCatalog.Accepted, limit.Token);
        try
        {
            await session.CloseAsync(new CancellationToken(canceled: true));
        }
        catch (OperationCanceledException)
        {
            // Cancellation can stop graceful close but must still release the store.
        }

        Assert.Equal(catalog, await ReadAsync(provider, null, limit.Token));
    }

    public static async Task UnreachableAsync(ILatticePersistenceProvider provider)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var error = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(null, AnyCatalog.Accepted, limit.Token).AsTask());
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
    }

    private static async Task<byte[]> ReadAsync(
        ILatticePersistenceProvider provider, ReadOnlyMemory<byte>? candidate, CancellationToken token)
    {
        var session = await provider.OpenAsync(candidate, AnyCatalog.Accepted, token);
        try
        {
            return session.Catalog.ToArray();
        }
        finally
        {
            await session.CloseAsync(token);
        }
    }
}
