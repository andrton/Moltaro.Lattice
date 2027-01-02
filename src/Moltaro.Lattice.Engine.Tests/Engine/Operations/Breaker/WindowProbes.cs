using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Operations.Breaker;

// The window of a generation is its own start plus the retention it began with, not the first generation's and not the
// retention configured now; the floor that refused an ID is never moved back by the clock
// (docs/design/operation-retry-protocol.md, "MemoryOnly" and "Expiry, cleanup and crash ordering").
public sealed class WindowProbes
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);

    private static async Task<EngineDatabase> OpenAsync(bool durable, ControlledProvider provider, ControlledTime time,
        TimeSpan retention) =>
        durable
            ? await DurableMaster.OpenAsync(provider, time, retention: retention, attempt: TimeSpan.FromHours(1),
                leadership: new ControlledTime())
            : await OperationMaster.OpenAsync(time, retention: retention);

    // The third generation starts two generation durations after the open, so its window ends at that start plus the
    // retention, two minutes later than the first generation's.
    [Theory]
    [InlineData(false, -1)]
    [InlineData(false, 0)]
    [InlineData(true, -1)]
    [InlineData(true, 0)]
    public async Task An_unused_id_of_a_later_generation_is_admitted_until_its_own_start_plus_the_retention_and_refused_at_it(bool durable, int ticks)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(durable, provider, time, Retention);
        var pieces = master.Set("Piece");
        time.Advance(2 * WriteCoordinator.GenerationDuration);
        var third = (await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound)).OperationId;
        Assert.Equal(3, third.Generation);
        var unused = new LatticeOperationId(third.History, third.Generation, Guid.NewGuid());

        time.Advance(Retention + TimeSpan.FromTicks(ticks));
        Assert.NotEqual(third.Generation, (await pieces.DeleteAsync(3L).AsTask().WaitAsync(Bound)).OperationId.Generation);
        if (ticks < 0)
        {
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(unused).AsTask().WaitAsync(Bound)).State);
            Assert.Equal(unused, (await pieces.DeleteAsync(2L, unused).AsTask().WaitAsync(Bound)).OperationId);
            if (durable)
            {
                Assert.Single(provider.Journal, entry => entry.OperationId == unused);
            }
        }
        else
        {
            await ExpectExpiredAsync(master, unused, 2L);
        }
    }

    // The retention grows from a minute to fifteen: the first generation keeps its window of a minute, and a receipt
    // admitted in it expires a minute after its admission.
    [Fact]
    public async Task A_longer_retention_does_not_lengthen_the_window_of_an_earlier_generation_or_its_receipts()
    {
        var time = new ControlledTime();
        await using var master = await OperationMaster.OpenAsync(time, retention: TimeSpan.FromMinutes(1));
        var pieces = master.Set("Piece");
        time.Advance(TimeSpan.FromSeconds(30));
        var admitted = await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        Assert.Equal(1, admitted.OperationId.Generation);
        var history = admitted.OperationId.History;
        var early = new LatticeOperationId(history, 1, Guid.NewGuid());
        var late = new LatticeOperationId(history, 1, Guid.NewGuid());
        master.ChangeOperationRetention(Retention);

        time.Advance(TimeSpan.FromSeconds(30) - Tick);
        Assert.Equal(early, (await pieces.DeleteAsync(2L, early).AsTask().WaitAsync(Bound)).OperationId);
        time.Advance(Tick);
        await ExpectExpiredAsync(master, late, 3L);

        time.Advance(TimeSpan.FromSeconds(30) - Tick);
        Assert.Equal(admitted, await pieces.DeleteAsync(1L, admitted.OperationId).AsTask().WaitAsync(Bound));
        time.Advance(Tick);
        await ExpectExpiredAsync(master, admitted.OperationId, 1L);
    }

    // An unused ID refused at the end of its window stays refused after the wall clock goes back, and on a durable
    // master after a reopen too: the refusal saved its floor first.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_id_refused_at_the_end_of_its_window_stays_refused_after_the_clock_goes_back(bool durable, bool reopen)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var master = await OpenAsync(durable, provider, time, Retention);
        try
        {
            var pieces = master.Set("Piece");
            var executed = await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound);
            var unused = new LatticeOperationId(executed.OperationId.History, executed.OperationId.Generation, Guid.NewGuid());
            time.Advance(Retention);
            await ExpectExpiredAsync(master, unused, 2L);

            time.AdjustUtc(-Retention / 2);
            if (reopen)
            {
                await master.DisposeAsync().AsTask().WaitAsync(Bound);
                master = await OpenAsync(durable, provider, time, Retention);
            }

            await ExpectExpiredAsync(master, unused, 2L);
            await ExpectExpiredAsync(master, executed.OperationId, 1L);
            if (durable)
            {
                Assert.DoesNotContain(provider.Journal, entry => entry.OperationId == unused);
            }
        }
        finally
        {
            await master.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }
}
