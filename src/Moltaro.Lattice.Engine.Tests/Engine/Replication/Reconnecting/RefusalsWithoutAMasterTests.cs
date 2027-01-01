using System.Net.Sockets;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// What a child without its master says when it refuses a write or an advisory lock: also why its last attempt to reach the
// master failed, for as long as it is away (docs/guide/replication.md).
public sealed class RefusalsWithoutAMasterTests
{
    [Fact]
    public async Task A_child_without_its_master_gives_the_failure_of_its_last_attempt_with_each_refusal_and_keeps_none_once_it_is_back()
    {
        await using var nodes = await PausedNodes.OpenAsync(100, 10_000);
        await nodes.LoseAsync(nextPause: 100);
        await AwayAsync(nodes.Child, LatticeStatusReasonEnum.ConnectionLost);
        Assert.Null(await LastFailureAsync(nodes.Child));

        // An attempt has failed once the pause after it has begun.
        await nodes.PassPauseAsync(100);
        await nodes.PauseArmedAsync(200);
        var first = await LastFailureAsync(nodes.Child);
        Assert.True(first is SocketException or IOException, $"The refusal does not say why the attempt failed: {first}");
        await nodes.PassPauseAsync(200);
        await nodes.PauseArmedAsync(400);
        var second = await LastFailureAsync(nodes.Child);
        Assert.True(second is SocketException or IOException, $"The refusal does not say why the attempt failed: {second}");
        Assert.NotSame(first, second);

        nodes.Link.Refusing = false;
        await nodes.PassPauseAsync(400);
        await BackAsync(nodes.Child, nodes.Link, pass: 2);
        await nodes.LoseAsync(nextPause: 800);
        await AwayAsync(nodes.Child, LatticeStatusReasonEnum.ConnectionLost);
        Assert.Null(await LastFailureAsync(nodes.Child));
    }

    // The same for a write and for an advisory lock.
    private static async Task<Exception?> LastFailureAsync(EngineDatabase child)
    {
        var write = await Assert.ThrowsAsync<LatticeException>(() => InsertAsync(child, 1_000).WaitAsync(Bound));
        var acquisition = await Assert.ThrowsAsync<LatticeException>(() => child.Locks.AcquireExclusiveAsync("away").AsTask().WaitAsync(Bound));
        Assert.Equal((LatticeErrorEnum.Unavailable, LatticeErrorEnum.Unavailable), (write.Error, acquisition.Error));
        Assert.Same(write.InnerException, acquisition.InnerException);
        return write.InnerException;
    }
}
