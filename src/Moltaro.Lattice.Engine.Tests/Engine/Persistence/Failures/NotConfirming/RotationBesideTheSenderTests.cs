using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A Durable master tells its children of a new generation at once (docs/design/operation-retry-protocol.md, "Expiry,
// cleanup and crash ordering"), whatever the sender of a child does when the store has rotated it. The clock of the
// heartbeats stands still, so that no sign of life brings the child the generation later.
public sealed class RotationBesideTheSenderTests
{
    private static readonly TimeSpan Generation = WriteCoordinator.GenerationDuration;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_idle_child_is_told_of_a_new_generation_at_once_also_when_its_sender_is_about_to_wait(bool aboutToWait)
    {
        var silence = new ControlledTime();
        using var looking = new HeldEngineCallback();
        var store = new StoreWithStandby { SilenceTime = silence };
        await using var master = await store.OpenAsync(listens: true);
        await using var child = await store.OpenChildAsync(master);
        await WaitsIdleAsync();
        var before = child.Forwarder!.Generation;

        if (aboutToWait)
        {
            // Woken as by a reply to another child, the sender reads the generation first and then, for the time to its next
            // heartbeat, this clock.
            silence.OnNextTimestamp(looking.Hold);
            master.Parts!.Delivery.Wake();
            await looking.ReachedAsync();
        }

        // The rotation and the retirement wait for a generation each. Once both do again, the wake of the rotation is over.
        await store.Time.AdvanceOnceArmedAsync(Generation, Generation, timers: 2);
        await Eventually.HoldsAsync(() => store.Time.TimersDueIn(Generation) == 2, () => $"The master did not end its own work: {store.Time.Describe()}.");
        var advertised = master.Parts!.Coordinator.AdvertisedGeneration;
        Assert.Equal(before + 1, advertised);
        looking.Release();

        await Eventually.HoldsAsync(() => child.Forwarder.Generation == advertised,
            () => $"The child holds the generation {child.Forwarder.Generation}, and its master has rotated to {advertised}. The clock of the heartbeats: {silence.Describe()}.");
        await WaitsIdleAsync();

        Task WaitsIdleAsync() => Eventually.HoldsAsync(() => silence.ArmedTimers == 1, () => $"The sender does not wait: {silence.Describe()}.");
    }
}
