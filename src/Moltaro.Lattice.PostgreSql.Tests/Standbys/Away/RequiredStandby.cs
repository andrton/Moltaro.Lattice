namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// The shared pair in the hands of one test: every commit of the first server waits for the standby, which leaves and returns
// as the test says. Disposed, it leaves the pair as the test found it: the standby streams, and no commit waits for it.
internal sealed class RequiredStandby : IAsyncDisposable
{
    private bool _away;

    private RequiredStandby(StreamingPair pair)
    {
        Pair = pair;
    }

    public StreamingPair Pair { get; }

    public static async Task<RequiredStandby> OfAsync(SharedPair shared)
    {
        var standby = new RequiredStandby(await shared.StartedAsync());
        try
        {
            await standby.Pair.RequireAsync(StreamingPair.StandbyName);
            await standby.Pair.UntilSynchronousAsync();
            return standby;
        }
        catch
        {
            await standby.DisposeAsync();
            throw;
        }
    }

    // From now on no commit is confirmed by the standby.
    public async Task LeaveAsync()
    {
        _away = true;
        await Pair.StopReceivingAsync();
    }

    // It first receives what it missed; the commits that wait are confirmed.
    public async Task ReturnAsync()
    {
        await Pair.StartReceivingAsync();
        await Pair.UntilSynchronousAsync();
        _away = false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_away)
        {
            await Pair.StartReceivingAsync();
        }

        await Pair.RequireAsync("");
    }
}
