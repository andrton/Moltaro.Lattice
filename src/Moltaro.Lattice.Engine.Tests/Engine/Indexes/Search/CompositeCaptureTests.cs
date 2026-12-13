using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.SearchAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

[Collection<ManagedAllocationCollection>]
public sealed class CompositeCaptureTests
{
    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void Each_new_composite_search_argument_costs_at_most_one_box_of_the_whole_key()
    {
        var pair = PrimaryKey.Create(1U, "ſOUTH");
        var triple = PrimaryKey.Create(1U, "ſOUTH", 2L);
        var four = PrimaryKey.Create(1U, "ſOUTH", 2L, Guid.Empty);
        var wide = PrimaryKey.Create(1U, "ſOUTH", 2L, Guid.Empty, 3);
        var box = Capture<object>(() => pair);
        Assert.True(box > 0);

        Check(() => IndexKey.Equal(PrimaryKey.Create(1U, "ſOUTH")));
        Check(() => IndexKey.Equal((PrimaryKey?)triple));
        Check(() => IndexKey.Equal(PrimaryKey.Create(1U, "ſOUTH", 2L, Guid.Empty)));
        Check(() => IndexKey.Equal(wide));
        Check(() => IndexKey.Equal(pair, triple), 2);
        Check(() => IndexKey.Equal(pair, triple, four), 3);
        Check(() => IndexKey.Equal(pair, triple, four, wide), 4);
        Check(() => IndexBound.Inclusive(pair));
        Check(() => IndexBound.Exclusive(wide));

        void Check<T>(Func<T> make, int count = 1)
        {
            var bytes = Capture(make);
            Assert.InRange(bytes, 0, count * Math.Min(box, 144));
            Assert.Equal(0, bytes % box);
        }
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void Typed_nulls_existing_boxes_and_existing_bounds_cost_no_further_capture()
    {
        object first = PrimaryKey.Create(1U, "ſOUTH");
        object last = PrimaryKey.Create(9U, "North");
        var lower = IndexBound.Inclusive(first);
        var upper = IndexBound.Exclusive(last);

        Assert.Equal(0, Capture(() => IndexKey.Equal<PrimaryKey?>(null)));
        Assert.Equal(0, Capture(() => IndexKey.Equal(first)));
        Assert.Equal(0, Capture(() => IndexKey.Equal(first, 9L, (PrimaryKey?)null, last)));
        Assert.Equal(0, Capture(() => IndexBound.Inclusive(first)));
        Assert.Equal(0, Capture(() => IndexBound.Exclusive(last)));
        Assert.Equal(0, Capture(() => IndexKey.All.Range(lower, upper)));
        Assert.Equal(0, Capture(() => lower.Value));
        Assert.Equal(0, Capture(() => upper.Value));
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task Binding_a_fresh_argument_costs_only_its_capture_over_the_same_scalar_search()
    {
        await using var database = await EngineMaster.OpenAsync(CompositeRow.Schema("1,2,3"));
        var sources = database.Set("Source");
        var stored = PrimaryKey.Create(1L, "South", 2);
        await sources.InsertAsync(new LatticeRecord(sources.EntityType) { ["Id"] = 1, ["Target"] = stored });
        var byId = sources.Index("ById");
        var byTarget = sources.Index("ByTarget");

        // Both searches return the same owned row. Only the search argument differs.
        var scalar = Measure(() => Count(byId.Find(IndexKey.Equal(1U))), 1);
        var fresh = Measure(() => Count(byTarget.Find(IndexKey.Equal(Supplied()))), 1);
        Assert.Equal(scalar + Capture(() => IndexKey.Equal(Supplied())), fresh);

        object boxed = Supplied();
        Assert.Equal(scalar, Measure(() => Count(byTarget.Find(IndexKey.Equal(boxed))), 1));

        var range = Measure(() => Count(byId.Find(IndexKey.All.Range(IndexBound.Inclusive(1U), null))), 1);
        var bounded = Measure(() => Count(byTarget.Find(IndexKey.All.Range(IndexBound.Inclusive(Supplied()), null))), 1);
        Assert.Equal(range + Capture(() => IndexBound.Inclusive(Supplied())), bounded);

        static PrimaryKey Supplied() => PrimaryKey.Create(1U, "ſOUTH", 2L);
    }

    // Keep the result beyond the measurement so a box must survive the factory call.
    private static long Capture<T>(Func<T> make)
    {
        T? held = default;
        var bytes = Measure(() =>
        {
            held = make();
            return 1;
        }, 1);
        GC.KeepAlive(held);

        return bytes;
    }
}
