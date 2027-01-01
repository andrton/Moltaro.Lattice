using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries;

// The records of a large collection lie in chunks of 64 KiB (docs/design/milestone-1-engine-contract.md). With a text in them
// a chunk holds whole records; others lie as bytes, so that one can begin in a chunk and end in the next. An index over
// members has the entries of all of them, and a search finds the members on either side of such a border and across it.
public sealed class MembersInSeveralChunksTests
{
    private const int Large = 1;
    private const int Beside = 2;

    // A number no member has before the change.
    private const int Other = 1_000_000;

    // The collection each index goes through.
    private static readonly (string Index, string Collection)[] Collections =
    [
        ("ByElement", "Elements"), ("ByMember", "Members"), ("ByKeyed", "Keyed"), ("ByValue", "Values"),
        ("ByRowAndLine", "Lines"), ("ByLineAndNote", "Lines"), ("ByInner", "Lines"), ("ByBox", "Box.Lines"),
    ];

    // So many members fill the first chunk of every collection, as the test checks first.
    [Theory(Skip = SkipReason.MemberIndexes)]
    [InlineData("Exact", 1_700)]
    [InlineData("Depot", 1_700)]
    [InlineData("Int64", 7_500)]
    public async Task Every_member_of_every_chunk_has_its_entry_and_is_found_after_writes_at_the_border_and_a_fresh_build(string type, int members)
    {
        var access = ShelfAccess.Of(type);
        var schema = access.Compile("Utf8");
        var borders = BordersOf(schema);
        var provider = new ControlledProvider();
        List<ShelfRow> stored = [Of(Large, members, (_, place) => place), Of(Beside, 3, (_, place) => Other - 1 - place)];

        Assert.All(borders, border => Assert.InRange(border.Value, 1, members - 2));

        await using (var master = await provider.OpenJournalOnlyAsync(schema))
        {
            foreach (var shelf in stored)
            {
                await access.InsertAsync(master, shelf);
            }

            Expect(master, "the insert");

            // The last record of the first chunk and the one after it get other members.
            stored[0] = Of(Large, members, (collection, place) => place == borders[collection] || place == borders[collection] - 1 ? Other + place : place);
            await access.ReplaceAsync(master, stored[0]);
            Expect(master, "a replace of the members at the border");

            await RemoveBeforeTheBorderAsync(master);
            Expect(master, "an update that removes a member before the border");
            OwnershipAudit.Expect(master);
        }

        await using var reopened = await provider.OpenJournalOnlyAsync(null);
        Expect(reopened, "a fresh build");

        // Of a List every later record moves by one place, the first of the second chunk into the first one.
        async Task RemoveBeforeTheBorderAsync(EngineDatabase master)
        {
            var before = stored[0];
            var update = master.Set("Shelf").CreateUpdate((long)Large);

            update.ListRemove("Elements", Place("Elements"));
            update.SetRemove("Members", before.Members[Place("Members")]);
            update.MapRemove("Keyed", before.Keyed[Place("Keyed")].Key);
            update.MapRemove("Values", before.Values[Place("Values")].Key);
            update.ListRemove("Lines", Place("Lines"));
            await update.CommitAsync();

            stored[0] = before with
            {
                Elements = Without(before.Elements!, Place("Elements")),
                Members = Without(before.Members, Place("Members")),
                Keyed = Without(before.Keyed, Place("Keyed")),
                Values = Without(before.Values, Place("Values")),
                Lines = Without(before.Lines, Place("Lines")),
            };

            int Place(string collection) => borders[collection] - 1;
        }

        void Expect(EngineDatabase database, string after)
        {
            MemberEntries.Expect(database, $"{type} after {after}", access.Indexes, stored);

            foreach (var (name, collection) in Collections)
            {
                var index = access.Index(name);
                var keys = index.KeysOf(stored[0]).ToList();
                var border = borders[collection];

                foreach (var place in new[] { 0, border - 1, border, border + 1, keys.Count - 1 })
                {
                    var search = new EverySearch(index.Index, keys[place], null, [], null, null);
                    var (found, _) = access.Find(database, null, (name, search.Key(new Random(place))), []);

                    Assert.True(found is [Large], $"{type} after {after}: {search} found [{string.Join(", ", found)}] by the member {place} of {collection}.");
                }
            }
        }

        // Each member of every collection is another one, of the number given for its place.
        ShelfRow Of(long id, int count, Func<string, int, int> numberOf)
        {
            return new ShelfRow(id)
            {
                Row = 1,
                Elements = [.. Members("Elements")],
                Members = [.. Members("Members")],
                Keyed = [.. Members("Keyed").Select((key, place) => (key, place % 3))],
                Values = [.. Members("Values").Select((value, place) => (place, (object?)value))],
                Lines = [.. Lines("Lines")],
                Box = [.. Lines("Box.Lines").Select((line, place) => (place, line))],
            };

            IEnumerable<object> Members(string collection) => Enumerable.Range(0, count).Select(place => ValueOf(type, numberOf(collection, place)));

            IEnumerable<ShelfRowLine> Lines(string collection) => Enumerable.Range(0, count).Select(place =>
                new ShelfRowLine(ValueOf(type, numberOf(collection, place)), place % 3, HasInner: true, ValueOf(type, (2 * Other) + numberOf(collection, place))));
        }
    }

    // For each collection of a shelf, how many records lie whole in its first chunk: the place of the one after them.
    private static Dictionary<string, int> BordersOf(LatticeSchema schema)
    {
        Assert.True(schema.TryGetEntityType("Shelf", out var shelf));
        var structure = RootLayout.Compile(shelf, schema).Structure;
        var borders = new Dictionary<string, int>();

        for (uint position = 0; structure.RootPath(position) is { } path; position++)
        {
            if (path[^1].Declaration.Type is LatticeFieldTypeEnum.List or LatticeFieldTypeEnum.Set or LatticeFieldTypeEnum.Map)
            {
                var record = structure.ElementOf((int)position);

                borders.Add(string.Join(".", path.Select(field => field.Name)), record.HoldsDescriptors ? record.RecordsPerChunk : ValueBlocks.ChunkPayload / record.Size);
            }
        }

        return borders;
    }

    // Every tenth text is longer than an entry of an index holds itself.
    private static object ValueOf(string type, int number) => type switch
    {
        "Exact" => $"{number} ".PadRight(number % 10 == 0 ? 100 : 10, 'x'),
        "Depot" => PrimaryKey.Create($"{number} ".PadRight(number % 10 == 0 ? 100 : 10, 'x'), number),
        _ => (long)number,
    };

    private static T[] Without<T>(T[] values, int place) => [.. values[..place], .. values[(place + 1)..]];
}
