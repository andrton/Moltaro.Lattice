using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Maintenance;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using static Moltaro.Lattice.Engine.Tests.Engine.Text.TextMetadataTestAccess;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Maintenance;

// Compaction moves the blocks that hold members and the long texts that entries share, and an index over members finds them
// where they lie then: for a write that is prepared and waits to be published, for a search that has begun, and after any writes.
public sealed class MembersUnderCompactionTests
{
    private const int Region = Arena.MaxBlockSize;

    // A text of this length takes a slot of 512 bytes, and no other block of the test does.
    private const int TextLength = 480;

    private const int SlotsOfARegion = Region / 512;

    private static readonly LatticeSchema Tagged = LatticeSchema.Compile($$"""
        {
          "StringEncoding": "Utf8",
          "EntityTypes": [
            {
              "Id": 1, "Name": "Tagged",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Label", "Type": "String" },
                { "Id": 3, "Name": "Tags", "Type": "List", "Element": { "Type": "String" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByLabel", "Fields": [2] }, { "Id": 2, "Name": "ByTag", "Fields": [[3, "Element"]] } ]
            },
            {{FullArena.FillerType}}
          ]
        }
        """);

    // The text lies alone in a region of a later segment, and an earlier one has a slot for it.
    [Fact]
    public async Task Long_text_is_found_by_the_entry_of_a_member_that_waited_to_be_published_while_compaction_ran_and_after_the_text_has_moved()
    {
        var persistence = new HeldPersistence(holding: false);
        await using var database = await EngineMaster.OpenAsync(Tagged, Inputs(persistence));
        var tagged = database.Set("Tagged");
        var fillers = database.Set("Filler");
        var text = new string('z', TextLength);

        for (var id = 1L; id <= SlotsOfARegion; id++)
        {
            await fillers.InsertAsync(new LatticeRecord(fillers.EntityType) { ["Id"] = id, ["Tag"] = $"{id:D4}".PadRight(TextLength, 't') });
        }

        await tagged.InsertAsync(RecordOf(1, text, []));
        await fillers.DeleteAsync(1L);
        database.DrainRetired();
        var textId = TextIds(database, "Tagged", "Label", [1L])[1L];
        var original = AddressOfTheText();

        persistence.Hold();

        try
        {
            var write = tagged.InsertAsync(RecordOf(2, "", [text, "short"])).AsTask();
            await persistence.NextAsync();
            Assert.False(write.IsCompleted, "The write was published before the test let it go.");

            for (var turn = 0; turn < 256; turn++)
            {
                MaintenanceStep.RunTurn(database);
            }

            persistence.ReleaseAll();
            await write.WaitAsync(Bound);
        }
        finally
        {
            persistence.ReleaseAll();
        }

        ExpectFound();

        for (var turn = 0; AddressOfTheText() == original; turn++)
        {
            Assert.True(turn < 40_000, "The text did not move.");
            MaintenanceStep.RunTurn(database);
        }

        ExpectFound();
        await tagged.DeleteAsync(1L);
        ExpectFound();
        await tagged.DeleteAsync(2L);
        Assert.Empty(tagged.Index("ByTag").Find(IndexKey.Equal(text)));
        OwnershipAudit.Expect(database);

        void ExpectFound()
        {
            Assert.Equal([2L], tagged.Index("ByTag").Find(IndexKey.Equal(text)).Select(found => found.Get<long>("Id")));
            Assert.Equal([2L], tagged.Index("ByTag").Find(IndexKey.Equal("short")).Select(found => found.Get<long>("Id")));
        }

        ArenaAddress AddressOfTheText() => UnderWrites(database, parts =>
        {
            Assert.True(parts.Arena.Texts.TryLocation(textId, out var address, out _));

            return address;
        });

        LatticeRecord RecordOf(long id, string label, List<string> tags) => new(tagged.EntityType) { ["Id"] = id, ["Label"] = label, ["Tags"] = tags };
    }

    [Theory]
    [InlineData("Exact")]
    [InlineData("Region")]
    public async Task Entries_and_searches_are_what_they_were_once_compaction_has_moved_what_deletes_left_sparse(string type)
    {
        // So many that blocks of one size take several regions: compaction moves a block only into another region of its size.
        const int Shelves = 480;
        var moved = 0L;
        var data = new ShelfData(ShelfAccess.Of(type), seed: 3, Shelves);
        await using var database = await EngineMaster.OpenAsync(data.Schema, Inputs(observe: turn => moved += turn.SlotBytes));
        await ShelfWrites.InsertAsync(database, data);

        while (data.Shelves.Count > Shelves / 4)
        {
            await database.Set("Shelf").DeleteAsync(data.Remove().Id);
        }

        // One search has begun and returned a shelf, and goes on over what has moved.
        using var begun = database.Set("Shelf").Index("ByRowAndLine").Find(IndexKey.All).GetEnumerator();
        Assert.True(begun.MoveNext());
        var found = new List<long> { begun.Current.Get<long>("Id") };

        for (var round = 0; round < 2; round++)
        {
            database.DrainRetired();

            for (var turn = 0; turn < 2_000; turn++)
            {
                MaintenanceStep.RunTurn(database);
            }

            Assert.True(moved > 0, "Compaction moved nothing.");

            while (begun.MoveNext())
            {
                found.Add(begun.Current.Get<long>("Id"));
            }

            MemberEntries.Expect(database, $"master after the round {round} of compaction", data);
            OwnershipAudit.Expect(database);

            for (var search = 0; search < 20; search++)
            {
                ShelfAnswer.Expect(database, data.On("master after compaction"), data.Access, data.Shelves, data.NextSearch(), data.Random);
            }

            if (round == 0)
            {
                Assert.Equal(data.Shelves.Where(shelf => shelf.Lines.Length > 0).Select(shelf => shelf.Id).Order(), found.Order());
                await ShelfWrites.ChangeAsync(database, data, changes: 60);
            }
        }
    }

    private static EngineTestInputs Inputs(HeldPersistence? persistence = null, Action<MaintenanceTurnSample>? observe = null) => new()
    {
        Arena = new ArenaOptions { SegmentSize = Region, MemoryLimit = 64L * 1024 * 1024 },
        DisableBackgroundMaintenance = true,
        Persistence = persistence,
        ObserveMaintenanceTurn = observe,
    };
}
