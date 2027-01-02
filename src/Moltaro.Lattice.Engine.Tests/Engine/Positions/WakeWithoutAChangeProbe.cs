using System.Diagnostics;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Tests.Engine.Positions;

// A child that loaded again is Ready before it wakes the waits of its clock (EngineDatabase.LoadAgainAsync). A wait that
// registers between the two is registered for its own sequence, and nothing it was registered with changes at the wake.
public sealed class WakeWithoutAChangeProbe(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_wait_that_registered_once_the_child_was_ready_ends_when_its_position_is_published(bool wokenAfterIt)
    {
        var clock = new PositionClock(1, ReadyLifecycle.Of(this)) { Follows = true };
        clock.Publish(255);
        var processor = Process.GetCurrentProcess().TotalProcessorTime;
        var waiting = clock.WaitAsync(clock.At(256), TimeSpan.FromSeconds(3), CancellationToken.None).AsTask();
        if (wokenAfterIt)
        {
            clock.WakeAll();
        }

        await Task.Delay(100);
        clock.Publish(256);
        clock.Wake();
        try
        {
            await waiting;
        }
        finally
        {
            output.WriteLine($"woken {wokenAfterIt}: the clock is at {clock.Sequence}, and the process used {(Process.GetCurrentProcess().TotalProcessorTime - processor).TotalMilliseconds:F0} ms of processor time.");
        }
    }
}
