using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Views;

public sealed class TypedViewProtectionTests
{
    [Fact]
    public async Task A_generated_view_keeps_the_state_and_position_it_sampled_while_a_replacement_is_published()
    {
        await using var database = await StampSchema.OpenAsync();
        var stamps = database.Set<StampSchema.Stamp>();
        var records = database.Set("Stamp");
        await stamps.InsertAsync(StampSchema.StampOf(1, 0));
        using var pause = new ViewerPause();
        var reading = OwnThread.Run(() =>
        {
            var found = stamps.TryView(1L, pause, static (StampView view, ViewerPause held) =>
            {
                Assert.Equal(0L, view.Number);
                held.Hold();
                return (view.Number, Label: view.Label.GetString(), Text: view.Text.GetString(), Data: view.Data.GetPart(0).ToArray());
            }, out var result);

            return (Found: found, Result: result);
        });
        await pause.EnteredAsync(reading);

        var replacement = await OwnThread.Run(() => OwnThread.Wait(stamps.ReplaceAsync(StampSchema.StampOf(1, 1)))).WaitAsync(Bound);
        Assert.True(records.TryView(1L, static view => view["Number"].Get<long>(), out var visible));
        Assert.Equal(1L, visible);
        database.DrainRetired();
        Assert.True(database.Counters.Arena.RetiredBytes > 0);

        pause.Release();
        var answer = await reading.WaitAsync(Bound);
        var expected = StampSchema.StampOf(1, 0);
        Assert.True(answer.Found);
        Assert.Equal((expected.Number, expected.Label, expected.Text), (answer.Result.Number, answer.Result.Label, answer.Result.Text));
        Assert.Equal(expected.Data, answer.Result.Data);
        Assert.Equal(replacement.Position, database.Position);
        database.DrainRetired();
        Assert.Equal(0, database.Counters.Arena.RetiredBytes);
    }

    [Fact]
    public async Task A_throwing_generated_view_releases_protection_before_the_callers_exception_filter()
    {
        await using var database = await StampSchema.OpenAsync();
        var stamps = database.Set<StampSchema.Stamp>();
        await stamps.InsertAsync(StampSchema.StampOf(1, 0));
        using var pause = new ViewerPause();
        var failure = new ArgumentException("The viewer deliberately failed.");
        var state = (Pause: pause, Failure: failure);
        LatticeViewFunc<StampView, (ViewerPause Pause, ArgumentException Failure), long> viewer = ThrowViewer;
        long retiredInFilter = -1;
        Exception? observed = null;
        var reading = OwnThread.Run(() =>
        {
            try
            {
                stamps.TryView(1L, state, viewer, out _);
            }
            catch (ArgumentException error) when (ObserveRelease())
            {
                observed = error;
            }
        });
        await pause.EnteredAsync(reading);

        await OwnThread.Run(() => OwnThread.Wait(stamps.ReplaceAsync(StampSchema.StampOf(1, 1)))).WaitAsync(Bound);
        database.DrainRetired();
        Assert.True(database.Counters.Arena.RetiredBytes > 0);
        pause.Release();

        await reading.WaitAsync(Bound);
        Assert.Equal(0, retiredInFilter);
        Assert.Same(failure, observed);

        bool ObserveRelease()
        {
            database.DrainRetired();
            retiredInFilter = database.Counters.Arena.RetiredBytes;
            return true;
        }
    }

    [Fact]
    public async Task A_fault_is_reported_before_the_first_binding_of_a_typed_view()
    {
        await using var database = await StampSchema.OpenAsync();
        var typed = database.Set<StampSchema.Stamp>();
        var named = database.Set("Stamp");
        await typed.InsertAsync(StampSchema.StampOf(1, 0));
        database.ArmFault(EngineFaultPointEnum.BeforePublication);
        await Assert.ThrowsAsync<LatticeException>(async () => await typed.InsertAsync(StampSchema.StampOf(2, 1)));
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, database.State);

        var namedError = Assert.Throws<LatticeException>(() => named.TryView(1L, static _ => Unexpected(), out _));
        var typedError = Assert.Throws<LatticeException>(() => typed.TryView(1L, static (StampListView _) => Unexpected(), out _));
        Assert.Equal(LatticeErrorEnum.Unavailable, typedError.Error);
        Assert.Equal(namedError.Message, typedError.Message);

        static int Unexpected() => throw new InvalidOperationException("A faulted database ran a viewer.");
    }
    private static long ThrowViewer(scoped StampView _, (ViewerPause Pause, ArgumentException Failure) state)
    {
        state.Pause.Hold();
        throw state.Failure;
    }
}
