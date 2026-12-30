using Moltaro.Lattice.Tests.Indexes.Walk;
using Moltaro.Lattice.TestSupport.ApplicationCode;

namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// What may happen between two steps of a lazy search by a set of values: an entity whose object could not be built, and
// writes that move an entity from one value to another. The search remembers across its values what it returned and
// where it stands (docs/design/ordered-index.md, "A set of values").
public sealed class SetSearchBetweenStepsTests
{
    private static readonly LatticeSchema HookedSchema = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Hooked", "ClrType": "{{typeof(HookedEntity).FullName}}",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Text", "Type": "String" } ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByText", "Fields": [2] } ]
            }
          ]
        }
        """);

    // The set accessor fails at each entity in turn, so also at the last one of a value, and at the only one.
    [Fact]
    public async Task Entity_that_fails_to_build_comes_at_the_next_step_and_every_entity_once_wherever_it_lies_in_its_value()
    {
        string[] texts = ["a", "a", "b", "c", "d", "d"];
        await using var database = await TestDatabases.OpenMasterAsync(HookedSchema);
        var hooked = database.Set<HookedEntity>();

        for (var id = 1; id <= texts.Length; id++)
        {
            await hooked.InsertAsync(new HookedEntity { Id = id, Text = texts[id - 1] });
        }

        for (var failing = 1; failing <= 5; failing++)
        {
            using var steps = hooked.Index("ByText").Find(IndexKey.In(["d", "a", "c"])).GetEnumerator();
            var returned = new List<(string Text, long Id)>();

            for (var step = 1; step <= 6; step++)
            {
                if (step == failing)
                {
                    HookedEntity.ArmSetText(() => throw new InvalidOperationException("The set accessor of the test failed."));

                    Assert.Throws<InvalidOperationException>(() => steps.MoveNext());

                    continue;
                }

                Assert.True(steps.MoveNext(), $"The search ended at its step {step}, after {returned.Count} entities, when the build at the step {failing} had failed.");
                returned.Add((steps.Current.Text, steps.Current.Id));
            }

            Assert.False(steps.MoveNext());

            // The entities of one text come in no order the contract states.
            Assert.Equal(["a", "a", "c", "d", "d"], returned.Select(entity => entity.Text));
            Assert.Equal([1L, 2L, 4L, 5L, 6L], returned.Select(entity => entity.Id).Order());
        }
    }

    [Fact]
    public async Task Entity_moved_from_one_value_to_another_comes_once_at_most_and_as_it_is_now()
    {
        // In the order of ByAB. The value 2 is not in the set.
        await using var database = await WalkSchema.OpenWithAsync("Utf8",
        [
            WalkRows.Of(1, a: 1, b: "b"), WalkRows.Of(2, a: 1, b: "c"), WalkRows.Of(3, a: 2, b: "a"),
            WalkRows.Of(4, a: 3, b: "a"), WalkRows.Of(5, a: 3, b: "b"), WalkRows.Of(6, a: 3, b: "c"),
            WalkRows.Of(7, a: 4, b: "a"), WalkRows.Of(8, a: 4, b: "b"),
        ]);
        var rows = database.Set<Row>();

        using var steps = rows.Index("ByAB").Find(IndexKey.In<int?>([4, 1, 3])).GetEnumerator();

        Assert.True(steps.MoveNext());
        Assert.Equal(1L, steps.Current.Id);

        // Returned, and ahead of the search again.
        await rows.ReplaceAsync(WalkRows.Of(1, a: 4, b: "c"));

        // Ahead of the search: changed where it is, moved to a later value, and moved out of the set.
        await rows.ReplaceAsync(WalkRows.Of(4, a: 3, b: "a", d: "changed"));
        await rows.ReplaceAsync(WalkRows.Of(5, a: 4, b: "d"));
        await rows.ReplaceAsync(WalkRows.Of(6, a: 2, b: "b"));

        // Behind the search, where it would come out of the order of the index.
        await rows.ReplaceAsync(WalkRows.Of(7, a: 1, b: "a"));

        var rest = new List<(long Id, int? A, string? B, string? D)>();

        while (steps.MoveNext())
        {
            rest.Add((steps.Current.Id, steps.Current.A, steps.Current.B, steps.Current.D));
        }

        Assert.Equal([(2L, 1, "c", null), (4L, 3, "a", "changed"), (8L, 4, "b", null), (5L, 4, "d", null)], rest);
    }
}
