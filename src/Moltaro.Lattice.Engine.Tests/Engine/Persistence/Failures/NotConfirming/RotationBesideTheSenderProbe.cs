using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// The generation rotates after the sender of an idle child has read the one it gives the child and before it waits: the
// sender reads its clock of the silence in between.
public sealed class RotationBesideTheSenderProbe
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_is_told_of_a_generation_that_rotates_while_its_sender_is_about_to_wait(bool beside)
    {
        var silence = new ControlledTime();
        var wakes = 0;
        var store = new StoreWithStandby { SilenceTime = silence, BeforeSendersWake = () => Interlocked.Increment(ref wakes) };
        await using var master = await store.OpenAsync(listens: true);
        await using var child = await store.OpenChildAsync(master);
        var before = child.Forwarder!.Generation;
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound).AsTask().WaitAsync(Bound);
        await Eventually.HoldsAsync(() => silence.ArmedTimers >= 1 && store.Time.ArmedTimers >= 2, "Nothing is idle.");
        var rotated = new TaskCompletionSource();

        void Rotate()
        {
            var woken = Volatile.Read(ref wakes);
            store.Time.Advance(WriteCoordinator.GenerationDuration);
            store.Time.DeliverDueTimers();
            SpinWait.SpinUntil(() => master.Parts!.Coordinator.AdvertisedGeneration > before && Volatile.Read(ref wakes) > woken, Bound);
            Thread.Sleep(50);
            rotated.SetResult();
        }

        if (beside)
        {
            // The heartbeat is due: its sender sends it, comes round, reads the generation and then this clock for the time
            // to the next one: the second time it is asked from here on.
            var looks = 0;
            void Look()
            {
                if (++looks < 3)
                {
                    silence.OnNextTimestamp(Look);
                }
                else
                {
                    Rotate();
                }
            }

            silence.OnNextTimestamp(Look);
            silence.Advance(TimeSpan.FromSeconds(10));
            await Task.Run(silence.DeliverDueTimers);
        }
        else
        {
            await Task.Run(Rotate);
        }

        await rotated.Task.WaitAsync(Bound);
        var advertised = master.Parts!.Coordinator.AdvertisedGeneration;
        await Eventually.HoldsAsync(() => child.Forwarder.Generation == advertised,
            () => $"The child holds {child.Forwarder.Generation} 10 s after its master rotated to {advertised}, and {silence.Describe()}.", TimeSpan.FromSeconds(10));
    }
}
