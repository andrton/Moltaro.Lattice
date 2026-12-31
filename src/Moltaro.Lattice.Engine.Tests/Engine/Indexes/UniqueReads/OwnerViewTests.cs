using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.NumberedNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// A view by the full key of a unique index ends as the view of the same entity by its primary key does, whatever the state of
// the database, the key and the viewer, and a viewer may read by unique values itself.
public sealed class OwnerViewTests
{
    private static readonly string[] Views = ["by class", "by name"];

    private static readonly string[] States = ["open", "faulted", "closed"];

    private static readonly string[] Keys = ["present", "absent", "refused"];

    private static readonly string[] Viewers = ["reads", "throws", "is null", "is bound to a wrong field"];

    public static TheoryData<string, string, string> Calls => new MatrixTheoryData<string, string, string>(States, Keys, Viewers);

    // Every call of a view by the value ends as the same call by the primary key.
    [Theory]
    [MemberData(nameof(Calls))]
    public async Task View_by_a_value_ends_as_the_view_by_key_does(string state, string key, string viewer)
    {
        await using var nodes = await NumberedNodes.OpenAsync("master");
        await nodes.WriteAsync(batch => batch.Insert(Of(1, 10)));

        if (state == "faulted")
        {
            using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.BeforePosition);
            var failing = Record.ExceptionAsync(() => OwnThread.Run(() => nodes.WriteAsync(batch => batch.Insert(Of(2, 20))))).AsTask();
            await held.ReachedAsync();
            held.Fail();
            Assert.NotNull(await failing.WaitAsync(Bound));
        }
        else if (state == "closed")
        {
            await nodes.Reader.CloseAsync().AsTask().WaitAsync(Bound);
        }

        foreach (var form in Views)
        {
            foreach (var hasState in new[] { false, true })
            {
                var byKey = OwnerRead.Told(() => View(nodes.Reader, form, hasState, viewer, key, byValue: false));
                var byValue = OwnerRead.Told(() => View(nodes.Reader, form, hasState, viewer, key, byValue: true));

                Assert.True(byKey == byValue, $"The view {form}{(hasState ? " with a state" : "")} of a key that is {key}, with a viewer that {viewer}, on a database that is {state}: by key {byKey}, by value {byValue}.");
            }
        }
    }

    // A viewer reads by the same value and by others, more deeply than one read at a time needs, while its entity is replaced.
    [Fact]
    public async Task Viewer_that_reads_by_unique_values_itself_sees_its_own_state_and_they_the_present()
    {
        await using var nodes = await NumberedNodes.OpenAsync("master");
        await nodes.WriteAsync(batch =>
        {
            batch.Insert(Of(1, 10));
            batch.Insert(Of(2, 20));
        });
        var index = nodes.Reader.Set<UniqueSchema.Numbered>().Index("ByNumber");

        var answer = await OwnThread.Run(() => ViewAndRead(8)).WaitAsync(Bound);

        Assert.Equal((10, 1L, 2L), answer);
        nodes.Reader.DrainRetired();
        Assert.Equal(0, nodes.Reader.DrainedCounters().Arena.RetiredBytes);

        // The number the outer view shows after everything, and the owners of the two numbers in the deepest one.
        (long Number, long? First, long? Second) ViewAndRead(int depth)
        {
            var found = index.TryView(IndexKey.Equal(10L), (NumberedView view) =>
            {
                var owner = view.Id;

                if (depth > 0)
                {
                    var (_, first, second) = ViewAndRead(depth - 1);
                    return (view.Number, first, second);
                }

                nodes.WriteMeanwhile(batch =>
                {
                    batch.Replace(Of(1, 20));
                    batch.Replace(Of(2, 10));
                });

                return (view.Number, index.Get(IndexKey.Equal(20L))?.Id, index.Get(IndexKey.Equal(10L))?.Id);
            }, out (long, long?, long?) result);
            Assert.True(found);

            return result;
        }
    }

    private static long? View(EngineDatabase database, string form, bool hasState, string viewer, string key, bool byValue)
    {
        var typed = database.Set<UniqueSchema.Numbered>();
        var named = database.Set("Numbered");

        if (viewer == "is bound to a wrong field")
        {
            return ViewAs<MisboundView>(static _ => 1);
        }

        LatticeViewFunc<LatticeRecordView, long>? record = viewer == "is null" ? null : view => viewer == "throws" ? throw new InvalidTimeZoneException() : view["Id"].Get<long>();
        LatticeViewFunc<NumberedView, long>? numbered = viewer == "is null" ? null : view => viewer == "throws" ? throw new InvalidTimeZoneException() : view.Id;

        if (form == "by class")
        {
            return ViewAs(numbered);
        }

        LatticeViewFunc<LatticeRecordView, int, long>? recordWithState = record is null ? null : (view, _) => record(view);

        if (byValue)
        {
            var index = named.Index("ByNumber");

            return (hasState ? index.TryView(NumberKey(), 1, recordWithState!, out var result) : index.TryView(NumberKey(), record!, out result)) ? result : null;
        }

        return key == "refused"
            ? (hasState ? named.TryView("x", 1, recordWithState!, out var refused) : named.TryView("x", record!, out refused)) ? refused : null
            : (hasState ? named.TryView(Id(), 1, recordWithState!, out var found) : named.TryView(Id(), record!, out found)) ? found : null;

        long Id() => key == "present" ? 1L : 5L;

        IndexKey NumberKey() => key == "refused" ? IndexKey.Equal("x") : IndexKey.Equal(10 * Id());

        long? ViewAs<TView>(LatticeViewFunc<TView, long>? viewAs)
            where TView : ILatticeEntityView<TView, UniqueSchema.Numbered>, allows ref struct
        {
            LatticeViewFunc<TView, int, long>? withState = viewAs is null ? null : (view, _) => viewAs(view);

            if (byValue)
            {
                var index = typed.Index("ByNumber");

                return (hasState ? index.TryView(NumberKey(), 1, withState!, out var result) : index.TryView(NumberKey(), viewAs!, out result)) ? result : null;
            }

            return key == "refused"
                ? (hasState ? typed.TryView("x", 1, withState!, out var refused) : typed.TryView("x", viewAs!, out refused)) ? refused : null
                : (hasState ? typed.TryView(Id(), 1, withState!, out var found) : typed.TryView(Id(), viewAs!, out found)) ? found : null;
        }
    }
}
