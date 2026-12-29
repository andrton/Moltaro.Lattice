namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// One pair for every test that promotes nobody, since each pair costs seconds. The first test that asks for it starts it, so
// that without Docker each test skips itself. One test uses it at a time (SharedPairCollection), through RequiredStandby.
public sealed class SharedPair : IAsyncDisposable
{
    private readonly Lazy<Task<StreamingPair>> _pair = new(StreamingPair.StartAsync);

    internal Task<StreamingPair> StartedAsync() => _pair.Value;

    public async ValueTask DisposeAsync()
    {
        if (_pair is { IsValueCreated: true, Value.IsCompletedSuccessfully: true })
        {
            await (await _pair.Value).DisposeAsync();
        }
    }
}
