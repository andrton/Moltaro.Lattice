using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Memory;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.SearchAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine;

[Collection<ManagedAllocationCollection>]
public sealed class CompositeAllocationTests
{
    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("Utf8")]
    [InlineData("Utf16")]
    public async Task A_fresh_short_or_reused_wide_key_requires_no_managed_allocation_for_a_hit_or_miss(string encoding)
    {
        var owner = Guid.Parse("36ff6bb7-b032-49d5-9366-06e87d900fbb");
        var region = Guid.Parse("ab500801-91d1-4536-b5fa-38733d7daa21");
        var text = new string('s', 70);
        var alias = new string('ſ', 70);
        var row = new CompositeRow { Name = text, Owner = owner, Region = region, Rank = 17 };
        var wide = PrimaryKey.Create(1, alias, 2UL, owner, 3L);
        var missing = PrimaryKey.Create(1, alias, 2UL, owner, 4L);

        await CheckAsync("4,7", () => PrimaryKey.Create(owner, region), () => PrimaryKey.Create(region, owner));
        await CheckAsync("1,2", () => PrimaryKey.Create(1U, alias), () => PrimaryKey.Create(2U, alias));
        await CheckAsync("1,2,3", () => PrimaryKey.Create(1U, alias, 2L), () => PrimaryKey.Create(1U, alias, 3L));
        await CheckAsync("1,2,3,4", () => PrimaryKey.Create(1, alias, 2UL, owner), () => PrimaryKey.Create(1, alias, 2UL, region));
        await CheckAsync("1,2,3,4,5", () => wide, () => missing);

        async Task CheckAsync(string ids, Func<PrimaryKey> present, Func<PrimaryKey> absent)
        {
            await using var database = await EngineMaster.OpenAsync(CompositeRow.Schema(ids, encoding));
            var typed = database.Set<CompositeRow>();
            var named = database.Set("Row");
            await typed.InsertAsync(row);
            var held = present();
            object boxed = held;
            object absentBox = absent();

            // Nothing is materialized by the viewer, and the string is compared
            // in place. The other reads miss so there is no owned copy to charge.
            Assert.Equal(0, Measure(() => typed.TryView(present(), static (CompositeRowView view) => view.Rank, out var value) ? value : -1, 17));
            Assert.Equal(0, Measure(() => named.TryView(present(), static view => view["Rank"].Get<int>(), out var value) ? value : -1, 17));
            Assert.Equal(0, Measure(() => typed.TryView(held, static (CompositeRowView view) => view.Rank, out var value) ? value : -1, 17));
            Assert.Equal(0, Measure(() => named.TryView(boxed, static view => view["Rank"].Get<int>(), out var value) ? value : -1, 17));
            Assert.Equal(0, Measure(() => typed.Get(absent()) is null ? 0 : 1, 0));
            Assert.Equal(0, Measure(() => named.Get(absent()) is null ? 0 : 1, 0));
            Assert.Equal(0, Measure(() => typed.TryGet(absent(), out _, out _) ? 1 : 0, 0));
            Assert.Equal(0, Measure(() => named.TryGet(absent(), out _) ? 1 : 0, 0));
            Assert.Equal(0, Measure(() => named.Get(absentBox) is null ? 0 : 1, 0));
            Assert.Equal(0, Measure(() => typed.TryGet(absentBox, out _) ? 1 : 0, 0));
        }
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task Reusing_a_search_on_a_composite_reference_allocates_only_what_the_same_scalar_search_does()
    {
        var name = new string('s', 65);
        var alias = new string('ſ', 65);
        await CheckAsync("1,2", PrimaryKey.Create(1L, name), PrimaryKey.Create(1U, alias));
        await CheckAsync("1,2,3", PrimaryKey.Create(1L, name, 2), PrimaryKey.Create(1U, alias, 2L));
        await CheckAsync("1,2,3,4", PrimaryKey.Create(1L, name, 2, Guid.Empty), PrimaryKey.Create(1U, alias, 2L, Guid.Empty));
        await CheckAsync("1,2,3,4,5", PrimaryKey.Create(1L, name, 2, Guid.Empty, (byte)3), PrimaryKey.Create(1U, alias, 2L, Guid.Empty, 3));

        static async Task CheckAsync(string ids, PrimaryKey stored, PrimaryKey supplied)
        {
            await using var database = await EngineMaster.OpenAsync(CompositeRow.Schema(ids));
            var sources = database.Set("Source");
            await sources.InsertAsync(new LatticeRecord(sources.EntityType) { ["Id"] = 1, ["Target"] = stored });
            var byId = sources.Index("ById");
            var byTarget = sources.Index("ByTarget");
            var options = new LatticeFindOptions();

            // Both walks project the same source record, including the owned
            // reference. Neither probe prepares its search argument here.
            var bound = IndexBound.Inclusive(supplied);
            Compare(IndexKey.Equal(1L), IndexKey.Equal(supplied));
            Compare(IndexKey.All.Range(IndexBound.Inclusive(1L), IndexBound.Inclusive(1L)), IndexKey.All.Range(bound, bound));

            void Compare(IndexKey scalar, IndexKey reference)
            {
                var control = Measure(() => Count(byId.Find(scalar)), 1);
                Assert.Equal(control, Measure(() => Count(byTarget.Find(reference)), 1));
                var page = Measure(() => OwnThread.Wait(byId.FindAsync(scalar, options)).Items.Count, 1);
                Assert.Equal(page, Measure(() => OwnThread.Wait(byTarget.FindAsync(reference, options)).Items.Count, 1));
            }
        }
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task A_reused_key_wider_than_the_inline_form_compares_every_part_without_a_temporary_array()
    {
        const int count = 129;
        var ids = Enumerable.Range(1, count).ToArray();
        var fields = ids.Select(i => new { Id = i, Name = $"Part{i}", Type = "Int32" });
        var schema = Schema.LatticeSchema.Compile(System.Text.Json.JsonSerializer.Serialize(new
        {
            EntityTypes = new[] { new { Id = 1, Name = "Wide", Fields = fields, PrimaryKey = ids } },
        }));
        await using var database = await EngineMaster.OpenAsync(schema);
        var set = database.Set("Wide");
        var record = new LatticeRecord(set.EntityType);
        foreach (var id in ids)
        {
            record[$"Part{id}"] = id;
        }

        await set.InsertAsync(record);
        var parts = ids.Select(id => (LatticeKeyPart)(long)id).ToArray();
        var hit = PrimaryKey.Create(parts);
        parts[^1] = -1;
        var miss = PrimaryKey.Create(parts);
        Assert.Equal(0, Measure(() => set.TryView(hit, static view => view["Part129"].Get<int>(), out var value) ? value : -1, count));
        Assert.Equal(0, Measure(() => set.TryGet(miss, out _) ? 1 : 0, 0));
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(5)]
    [InlineData(17)]
    [InlineData(129)]
    public void A_fresh_wide_key_owns_only_one_array_even_when_every_call_has_a_different_value(int count)
    {
        var parts = Enumerable.Range(0, count).Select(i => (LatticeKeyPart)i).ToArray();
        var last = 0;
        var held = default(PrimaryKey);
        int Prepare()
        {
            parts[^1] = ++last;
            held = PrimaryKey.Create(parts);
            return held.Get<int>(count - 1) == last ? held.Count : -1;
        }

        Assert.Equal(RuntimeLayout.ArrayBytes(typeof(LatticeKeyPart), count), Measure(Prepare, count));
        Assert.Equal(2, held.Get<int>(count - 1));
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task A_different_five_part_key_on_each_read_costs_only_its_array()
    {
        await using var database = await EngineMaster.OpenAsync(CompositeRow.Schema());
        var records = database.Set("Row");
        await database.Set<CompositeRow>().InsertAsync(new CompositeRow());
        var number = 1;
        var bytes = Measure(() =>
        {
            var key = PrimaryKey.Create(++number, "South", 2L, Guid.Empty, 3);
            return records.Get(key) is null ? 0 : 1;
        }, 0);

        Assert.Equal(RuntimeLayout.ArrayBytes(typeof(LatticeKeyPart), 5), bytes);
        Assert.Equal(3, number);
    }
}
