using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.SearchAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// A view by the full key of a unique index allocates nothing and an owned read what the read of the same entity by its
// primary key does, whatever the key is made of: a read that finds nothing allocates nothing. The key is made before the
// read is measured, as an application makes it (ValueSetAllocationTests).
[Collection<ManagedAllocationCollection>]
public sealed class OwnerReadAllocationTests
{
    // Longer than the bytes of a text a search key takes on the stack (SearchKey.TextBytesPerPart).
    private const int Long = 300;

    [Theory]
    [InlineData("a number", 8)]
    [InlineData("a text", 8)]
    [InlineData("a text", Long)]
    [InlineData("a text without case", 8)]
    [InlineData("a text without case", Long)]
    [InlineData("six fields", 8)]
    [InlineData("six fields", Long)]
    public async Task View_allocates_nothing_and_an_owned_read_the_entity_alone(string what, int length)
    {
        await using var database = await EngineMaster.OpenAsync(EveryKeySchema.Schema);
        var byId = database.Set<EveryKeySchema.Keyed>();
        var recordsById = database.Set("Keyed");

        for (var id = 1L; id <= 3; id++)
        {
            await byId.InsertAsync(EveryKeySchema.Of(id, length));
        }

        var (index, present) = KeyOf(what, 2, length);
        var (_, absent) = KeyOf(what, 9, length);
        var byKey = byId.Index(index);
        var recordsByKey = recordsById.Index(index);
        var number = recordsById.EntityType.GetField("Number");

        var entity = Measure(() => byId.Get(2L) is null ? 0 : 1, found: 1);
        var record = Measure(() => recordsById.Get(2L) is null ? 0 : 1, found: 1);

        Expect(entity, 0, "Get through the class", key => byKey.Get(key) is not null);
        Expect(entity, 0, "TryGet through the class", key => byKey.TryGet(key, out _));
        Expect(entity, 0, "TryGet with the revision through the class", key => byKey.TryGet(key, out _, out _));
        Expect(record, 0, "Get by name", key => recordsByKey.Get(key) is not null);
        Expect(record, 0, "TryGet by name", key => recordsByKey.TryGet(key, out _));
        Expect(record, 0, "TryGet with the revision by name", key => recordsByKey.TryGet(key, out _, out _));

        Expect(0, 0, "TryView through the class", key => byKey.TryView(key, static (KeyedView view) => view.Number, out _));
        Expect(0, 0, "TryView with a state through the class", key => byKey.TryView(key, 1L, static (KeyedView view, long added) => view.Number + added, out _));
        Expect(0, 0, "TryView by name", key => recordsByKey.TryView(key, static (LatticeRecordView view) => view["Number"].Get<long>(), out _));
        Expect(0, 0, "TryView with a state by name", key => recordsByKey.TryView(key, number, static (LatticeRecordView view, Lattice.Schema.LatticeField field) => view[field].Get<long>(), out _));

        void Expect(long found, long nothing, string form, Func<IndexKey, bool> read)
        {
            var ofPresent = Measure(() => read(present) ? 1 : 0, found: 1);
            var ofAbsent = Measure(() => read(absent) ? 1 : 0, found: 0);

            Assert.True((found, nothing) == (ofPresent, ofAbsent),
                $"{form} by {what} allocated {ofPresent} bytes for an entity and {ofAbsent} for none, not {found} and {nothing}.");
        }
    }

    // The index and its key for the entity of the id. Every value has the type of its field.
    private static (string Index, IndexKey Key) KeyOf(string what, long id, int length)
    {
        var name = EveryKeySchema.NameOf(id, length);

        return what switch
        {
            "a number" => ("ByNumber", IndexKey.Equal(10 * id)),
            "a text" => ("ByName", IndexKey.Equal(name)),
            "a text without case" => ("ByNick", IndexKey.Equal(name.ToUpperInvariant())),
            "six fields" => ("BySix", IndexKey.Equal(1, "b", 3L, "d").ThenEqual(5).ThenEqual(name)),
            _ => throw new ArgumentOutOfRangeException(nameof(what), what, "No such key."),
        };
    }
}
