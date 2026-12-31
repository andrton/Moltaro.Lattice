using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.SearchAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.EveryType;

// By a key of every type a unique index holds, and of up to twenty-eight fields, a view allocates nothing, an owned read what
// the read of the same entity by its primary key does, and a read that finds nothing allocates nothing. A key of up to four
// values may give them in another type than that of the field.
[Collection<ManagedAllocationCollection>]
public sealed class OwnerReadsOfEveryKeyAllocationTests
{
    [Theory]
    [InlineData("Utf8")]
    [InlineData("Utf16")]
    public async Task Read_by_one_value_of_every_type_allocates_the_entity_alone(string encoding)
    {
        EveryIndex[] indexes = [.. EveryField.All.Select(field => new EveryIndex($"By{field.Name}", [field], Unique: true))];
        await using var database = await EngineMaster.OpenAsync(EverySchema.Compile<long>("Int64", encoding, indexes));
        var random = new Random(1);

        // Text values of every length, and for each type every value the model has, one after another.
        for (var turn = 0; turn < 13; turn++)
        {
            await database.Set<EveryEntity<long>>().UpsertAsync(RowOf(turn).ToEntity<long>());

            foreach (var index in indexes)
            {
                Expect(database, index, [ValueOf(index.Fields[0], turn)], [OtherThan(index.Fields[0], turn)], random, respelled: turn % 2 == 0);
            }
        }
    }

    [Theory]
    [InlineData("Utf8", 2)]
    [InlineData("Utf8", 4)]
    [InlineData("Utf8", 5)]
    [InlineData("Utf8", 6)]
    [InlineData("Utf8", 28)]
    [InlineData("Utf16", 4)]
    [InlineData("Utf16", 5)]
    [InlineData("Utf16", 28)]
    public async Task Read_by_the_values_of_several_fields_allocates_the_entity_alone(string encoding, int width)
    {
        EveryIndex[] indexes = [.. Enumerable.Range(0, EveryField.All.Count / width).Select(place => new EveryIndex($"Part{place}", [.. EveryField.All.Skip(place * width).Take(width)], Unique: true))];
        await using var database = await EngineMaster.OpenAsync(EverySchema.Compile<long>("Int64", encoding, indexes));
        var random = new Random(1);

        foreach (var turn in new[] { 1, 9, 12 })
        {
            await database.Set<EveryEntity<long>>().UpsertAsync(RowOf(turn).ToEntity<long>());

            foreach (var index in indexes)
            {
                object[] present = [.. index.Fields.Select(field => ValueOf(field, turn))];

                // The one that differs in its last field is told from the entity by that field alone.
                object[] absent = [.. present[..^1], OtherThan(index.Fields[^1], turn)];
                Expect(database, index, present, absent, random, respelled: width <= 4);
            }
        }
    }

    private static object ValueOf(EveryField field, int turn) => field.Pool[turn % field.Pool.Length];

    // The next value the comparison of the field holds different: "a" is followed by "A" among the texts.
    private static object OtherThan(EveryField field, int turn)
    {
        var next = turn + 1;

        while (field.Compare(ValueOf(field, turn), ValueOf(field, next)) == 0)
        {
            next++;
        }

        return ValueOf(field, next);
    }

    private static EveryRow RowOf(int turn) => EveryRow.Of(1L, EveryField.All.ToDictionary(field => field.Name, field => (object?)ValueOf(field, turn)));

    private static void Expect(EngineDatabase database, EveryIndex index, object[] presentValues, object[] absentValues, Random random, bool respelled)
    {
        var byId = database.Set<EveryEntity<long>>();
        var recordsById = database.Set("Every");
        var byKey = byId.Index(index.Name);
        var recordsByKey = recordsById.Index(index.Name);
        var present = KeyOf(presentValues);
        var absent = KeyOf(absentValues);
        var entity = Measure(() => byId.Get(1L) is null ? 0 : 1, found: 1);
        var record = Measure(() => recordsById.Get(1L) is null ? 0 : 1, found: 1);

        Expect(entity, "Get", key => byKey.Get(key) is not null);
        Expect(entity, "TryGet with revision", key => byKey.TryGet(key, out _, out _));
        Expect(record, "Get by name", key => recordsByKey.Get(key) is not null);
        Expect(record, "TryGet with revision by name", key => recordsByKey.TryGet(key, out _, out _));
        Expect(0, "TryView", key => byKey.TryView(key, static (EveryView<long> view) => view.Record["Count"].Get<int>(), out _));
        Expect(0, "TryView with state", key => byKey.TryView(key, 1, static (EveryView<long> view, int added) => view.Record["Count"].Get<int>() + added, out _));
        Expect(0, "TryView by name", key => recordsByKey.TryView(key, static (LatticeRecordView view) => view["Count"].Get<int>(), out _));
        Expect(0, "TryView with state by name", key => recordsByKey.TryView(key, 1, static (LatticeRecordView view, int added) => view["Count"].Get<int>() + added, out _));

        IndexKey KeyOf(object[] values)
        {
            var given = respelled ? [.. index.Fields.Select((field, place) => field.Respell(values[place], random))] : values;

            var key = given.Length switch
            {
                1 => IndexKey.Equal(given[0]),
                2 => IndexKey.Equal(given[0], given[1]),
                3 => IndexKey.Equal(given[0], given[1], given[2]),
                _ => IndexKey.Equal(given[0], given[1], given[2], given[3]),
            };

            return given.Skip(4).Aggregate(key, static (made, value) => made.ThenEqual(value));
        }

        void Expect(long found, string form, Func<IndexKey, bool> read)
        {
            var ofPresent = Measure(() => read(present) ? 1 : 0, found: 1);
            var ofAbsent = Measure(() => read(absent) ? 1 : 0, found: 0);

            Assert.True((found, 0) == (ofPresent, ofAbsent),
                $"{form} by {index}, {(respelled ? "respelled" : "as declared")}, of ({string.Join(" | ", presentValues.Select(ModelEntry.Show))}) allocated {ofPresent} bytes for an entity and {ofAbsent} for none, not {found} and 0.");
        }
    }
}
