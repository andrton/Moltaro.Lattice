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
        var missing = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(null, AnyCatalog.Accepted, 0, token).AsTask());
        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, missing.Error);

        byte[] original = [0, 1, 255, 0];
        var candidate = original.ToArray();
        var session = await provider.OpenAsync(candidate, AnyCatalog.Accepted, 0, token);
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

            var again = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(null, AnyCatalog.Accepted, 0, token).AsTask())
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
                return (bytes, await provider.OpenAsync(bytes, AnyCatalog.Accepted, 0, token), null);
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
        var session = await provider.OpenAsync(catalog, AnyCatalog.Accepted, 0, limit.Token);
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

    // The engine's check of the stored catalog (ILatticePersistenceProvider.OpenAsync), on a fresh store with one
    // commit: an exception of the check ends the open as it was thrown, and the store then opens with its catalog
    // and its journal. A provider with a leadership number supplies how it is read: a refused open leaves it as it was.
    public static async Task CatalogCheckAsync(ILatticePersistenceProvider provider, Func<Task<long>>? leadershipNumber = null)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var token = limit.Token;
        byte[] catalog = [7, 0, 255];
        var checks = new List<byte[]>();
        var created = await provider.OpenAsync(catalog, stored => checks.Add(stored.ToArray()), 0, token);
        try
        {
            Assert.Empty(checks);
            Assert.Equal(1ul, await created.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token));
        }
        finally
        {
            await created.CloseAsync(token);
        }

        var number = leadershipNumber is null ? 0 : await leadershipNumber();
        var refusal = new LatticeException(LatticeErrorEnum.InvalidConfiguration, "The check refuses the stored catalog.");

        var refused = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(new byte[] { 9 }, stored =>
        {
            checks.Add(stored.ToArray());
            throw refusal;
        }, 0, token).AsTask());

        Assert.Same(refusal, refused);
        Assert.Equal(catalog, Assert.Single(checks));
        if (leadershipNumber is not null)
        {
            Assert.Equal(number, await leadershipNumber());
        }

        checks.Clear();
        var reopened = await provider.OpenAsync(null, stored => checks.Add(stored.ToArray()), 0, token);
        try
        {
            Assert.Equal(catalog, Assert.Single(checks));
            Assert.Equal(catalog, reopened.Catalog.ToArray());
            Assert.Equal(1ul, reopened.HeadAtOpen.Sequence);
        }
        finally
        {
            await reopened.CloseAsync(token);
        }
    }

    public static async Task UnreachableAsync(ILatticePersistenceProvider provider)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var error = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(null, AnyCatalog.Accepted, 0, limit.Token).AsTask());
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
    }

    private static async Task<byte[]> ReadAsync(
        ILatticePersistenceProvider provider, ReadOnlyMemory<byte>? candidate, CancellationToken token)
    {
        var session = await provider.OpenAsync(candidate, AnyCatalog.Accepted, 0, token);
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
