using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;
using Moltaro.Lattice.TestSupport.Positions;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// The same scenarios run for every provider. All observations are from the public database API.
internal static class DurableOpening
{
    public static async Task CreateAndReopenAsync(ILatticePersistenceProvider provider)
    {
        var missing = await Assert.ThrowsAsync<LatticeException>(() => OpenAsync(provider));
        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, missing.Error);

        var schema = DurableSchema.Compile();
        LatticePosition position;
        await using (var created = await OpenAsync(provider, schema))
        {
            position = created.Position;
            Assert.True(position.IsValid);
            Assert.Equal(0ul, PositionSequence.Of(position));
            Assert.Equal(DurableSchema.Saved(schema), DurableSchema.Saved(created.Schema));
        }

        await using var reopened = await OpenAsync(provider);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, reopened.State);
        Assert.Equal(position, reopened.Position);
        Assert.Equal(DurableSchema.Saved(schema), DurableSchema.Saved(reopened.Schema));
    }

    public static async Task DifferentSchemaAsync(ILatticePersistenceProvider provider)
    {
        var original = DurableSchema.Compile();
        var renamed = DurableSchema.Compile(name: "Product");
        var version = DurableSchema.Compile(version: 2);
        Assert.Equal(original.Fingerprint, renamed.Fingerprint);
        Assert.Equal(original.Fingerprint, version.Fingerprint);

        LatticePosition position;
        await using (var created = await OpenAsync(provider, original))
        {
            position = created.Position;
        }

        foreach (var other in new[] { renamed, version, DurableSchema.Compile(quantity: "Int64") })
        {
            var mismatch = await Assert.ThrowsAsync<LatticeException>(() => OpenAsync(provider, other));
            Assert.Equal(LatticeErrorEnum.InvalidSchema, mismatch.Error);
            await using var reopened = await OpenAsync(provider, DurableSchema.Compile());
            Assert.Equal(position, reopened.Position);
            Assert.Equal(DurableSchema.Saved(original), DurableSchema.Saved(reopened.Schema));
        }
    }

    public static async Task SecondMasterAsync(ILatticePersistenceProvider provider, string store)
    {
        LatticePosition position;
        await using (var first = await OpenAsync(provider, DurableSchema.Compile()))
        {
            position = first.Position;
            await RefusedAsync(provider, store);
            await RefusedAsync(provider, store);
            Assert.Equal(position, first.Position);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, first.State);
            await first.WaitForPositionAsync(position);
        }

        await using var successor = await OpenAsync(provider);
        Assert.Equal(position, successor.Position);
    }

    public static async Task RefusedAsync(ILatticePersistenceProvider provider, string store)
    {
        var error = await Assert.ThrowsAsync<LatticeException>(() => OpenAsync(provider))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.Contains(store, error.Message);
        Assert.Contains("master", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task UnreachableAsync(ILatticePersistenceProvider provider)
    {
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = DurableSchema.Compile(),
            PersistenceProvider = provider,
            OpenTimeout = TimeSpan.FromSeconds(1)
        };
        var error = await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(options).AsTask())
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
    }

    // The master the shared scenarios of a Durable master open: with a schema it creates the store, without one it
    // opens the store as it is, with the default timeout of an open.
    public static Task<ILatticeDatabase> OpenAsync(ILatticePersistenceProvider provider, LatticeSchema? schema = null) =>
        LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = provider, Schema = schema }).AsTask();
}
