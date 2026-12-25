using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// A child whose master is away spends its time in the pause between two attempts to reach it. Closed there, it lets go of
// what it held as any closed instance does (NothingHeldAfterCloseTests). Its clocks stand still, so that a pause that
// outlives the close keeps what it holds for good.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class NothingHeldByAPausingChildTests
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task Child_closed_while_it_waits_for_its_next_attempt_closes_at_once_and_holds_none_of_its_parts()
    {
        await using var master = await Returning.OpenMasterAsync();
        await Returning.InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        var time = new ControlledTime();
        var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address, Pause, Pause), StoppedClocks(time));
        var parts = Reference(child);
        link.Cut(refusing: true);
        await link.AttemptAsync(2);
        await Eventually.HoldsAsync(() => time.HasTimerDueIn(Pause), "The child does not pause before its next attempt.");

        await child.CloseAsync().AsTask().WaitAsync(Bound);

        Assert.Equal(0, time.LiveTimers);
        string[] held = [];
        await Eventually.HoldsAsync(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            held = [.. parts.Where(part => part.Reference.IsAlive).Select(part => part.Name)];
            return held.Length == 0;
        }, () => $"The closed child still holds {string.Join("; ", held)}.");
        GC.KeepAlive(child);
    }

    // In a frame of its own, so that nothing of the test's frame references a part.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string Name, WeakReference Reference)[] Reference(EngineDatabase child) =>
    [
        ("the follower of its last connection", new WeakReference(child.Follower!)),
        ("the arena", new WeakReference(child.Parts!.Arena)),
        ("the text table", new WeakReference(child.Parts!.Arena.Texts)),
    ];

    private static EngineTestInputs StoppedClocks(TimeProvider time) => new()
    {
        OperationTime = time,
        PositionWaitTime = time,
        DeliveryTime = time,
        SilenceTime = time,
        ChildSilenceTime = time,
        MaintenanceTimeProvider = time,
    };
}
