using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries;

// A write changes the entries whose key came or went and copies no node for the others (docs/decisions/index-access.md).
// The same write is made in two databases that differ in the indexes alone, while a read holds what they retire: what the
// second retires beside the first are the nodes of the indexes.
public sealed class UntouchedEntriesTests
{
    // The other shelf of each database, which the held read reads.
    private static readonly ShelfRow Other = new(2) { Elements = [700L], Members = [700L], Keyed = [(700L, 1)], Values = [(1, 700L)], Lines = [LineOf(700L, 1)] };

    private static readonly ShelfRow Numbers = new(1)
    {
        Row = 1,
        Note = "a",
        Elements = [5L, 9L, null, 5L],
        Members = [5L, 9L],
        Keyed = [(5L, 1), (9L, 2)],
        Values = [(1, 5L), (2, 9L), (3, 5L)],
        Lines = [LineOf(5L, 1), null, LineOf(9L, 2), LineOf(5L, 1)],
        Box = [(1, LineOf(5L, 1)), (2, LineOf(9L, 2))],
    };

    [Theory]
    [InlineData("nothing")]
    [InlineData("the order of the members")]
    public async Task Replace_that_changes_nothing_or_the_order_alone_touches_no_entry(string what)
    {
        var after = what == "nothing"
            ? Numbers
            : Numbers with
            {
                Elements = [.. Numbers.Elements!.Reverse()],
                Members = [.. Numbers.Members.Reverse()],
                Keyed = [.. Numbers.Keyed.Reverse()],
                Values = [.. Numbers.Values.Reverse()],
                Lines = [.. Numbers.Lines.Reverse()],
                Box = [.. Numbers.Box!.Reverse()],
            };

        await ExpectUntouchedAsync("Int64", Numbers, AllOf("Int64"), (access, database) => access.ReplaceAsync(database, after));
    }

    [Theory]
    [InlineData("Folded", "steel", "STEEL")]
    [InlineData("Region", "steel", "Steel")]
    public async Task Replace_that_changes_the_spelling_of_a_text_alone_touches_no_entry(string type, string before, string after) =>
        await ExpectUntouchedAsync(type, Spelled(before), AllOf(type), (access, database) => access.ReplaceAsync(database, Spelled(after)), other: Spelled("wood") with { Id = 2 });

    // An entry holds a text of 64 bytes itself and refers to a longer one. In UTF-8 the one letter takes two bytes and its other
    // case three, so the same text is held in one spelling and referred to in the other.
    [Theory]
    [InlineData('\u023A', '\u2C65')]
    [InlineData('\u2C65', '\u023A')]
    public async Task Entry_keeps_its_text_when_the_member_is_spelled_in_as_many_bytes_as_an_entry_holds_or_in_more(char before, char after)
    {
        var access = ShelfAccess.Of("Folded");
        var (first, second) = (new string(before, 32), new string(after, 32));
        await using var database = await EngineMaster.OpenAsync(access.Compile("Utf8"));
        await access.InsertAsync(database, Spelled(first));

        await access.ReplaceAsync(database, Spelled(second));
        database.DrainRetired();

        foreach (var name in new[] { "ByElement", "ByMember" })
        {
            var entry = Assert.Single(IndexContents.Of(database, "Shelf", name).Entries);

            Assert.Equal(first, entry.Key[0]);
            Assert.Single(database.Set("Shelf").Index(name).Find(IndexKey.Equal(first)));
            Assert.Single(database.Set("Shelf").Index(name).Find(IndexKey.Equal(second)));
        }
    }

    [Fact]
    public async Task Replace_that_changes_the_scale_of_a_Decimal_or_the_sign_of_a_zero_alone_touches_no_entry()
    {
        await ExpectUntouchedAsync("Decimal", Spelled(1.0m), AllOf("Decimal"), (access, database) => access.ReplaceAsync(database, Spelled(1.00m)), other: Spelled(7m) with { Id = 2 });
        await ExpectUntouchedAsync("Float64", Spelled(0.0), AllOf("Float64"), (access, database) => access.ReplaceAsync(database, Spelled(-0.0)), other: Spelled(7.0) with { Id = 2 });
    }

    [Fact]
    public async Task Partial_update_of_a_field_outside_the_key_or_of_another_collection_touches_no_entry()
    {
        string[] withoutTheNote = [.. AllOf("Int64").Where(index => index != "ByLineAndNote")];

        await ExpectUntouchedAsync("Int64", Numbers, withoutTheNote, (_, database) => UpdateAsync(database, update => update.Assign("Note", "b")));
        await ExpectUntouchedAsync("Int64", Numbers, ["ByElement", "ByLineAndNote", "ByRow"], (_, database) => UpdateAsync(database, update => update.SetAdd("Members", 11L)));
    }

    // Of two lines of one value and one number, and of two equal numbers in a List, one goes or comes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Write_that_takes_or_adds_one_of_two_equal_members_touches_no_entry(bool byUpdate)
    {
        string[] indexes = ["ByElement", "ByRowAndLine", "ByLineAndNote", "ByInner", "ByValue"];
        var fewer = Numbers with { Elements = Numbers.Elements![..3], Lines = Numbers.Lines[..3], Values = Numbers.Values[..2] };

        if (!byUpdate)
        {
            await ExpectUntouchedAsync("Int64", Numbers, indexes, (access, database) => access.ReplaceAsync(database, fewer));
            await ExpectUntouchedAsync("Int64", fewer, indexes, (access, database) => access.ReplaceAsync(database, Numbers));

            return;
        }

        await ExpectUntouchedAsync("Int64", Numbers, indexes, (_, database) => UpdateAsync(database, update =>
        {
            update.ListRemove("Elements", 0);
            update.ListRemove("Lines", 3);
            update.MapRemove("Values", 3);
        }));
        await ExpectUntouchedAsync("Int64", fewer, indexes, (_, database) => UpdateAsync(database, update =>
        {
            update.ListAppend("Elements", 9L);
            update.MapSet("Values", 4, 5L);
        }));
    }

    // The member 0 lies in the first leaf and the one that changes in the last, so that an entry touched for a key that both
    // states have costs a leaf of its own.
    [Theory]
    [InlineData("ByElement")]
    [InlineData("ByRowAndLine")]
    public async Task Key_that_both_states_have_costs_the_write_nothing_beside_the_one_that_changes(string index)
    {
        var alone = await NodesOfTheChangeAsync(kept: []);
        var besideKept = await NodesOfTheChangeAsync(kept: [0L]);

        Assert.True(alone > 0, "The change of a key retired no node.");
        Assert.Equal(alone, besideKept);

        async Task<long> NodesOfTheChangeAsync(object?[] kept)
        {
            const int Between = 180;
            var access = ShelfAccess.Of("Int64");
            var shelves = new List<ShelfRow> { Of(1, [.. kept, 10_000L]) };
            shelves.AddRange(Enumerable.Range(2, Between).Select(id => Of(id, [(long)id])));

            return await NodeBytesAsync(access, [access.Index(index)], shelves, database => access.ReplaceAsync(database, Of(1, [.. kept, 10_001L])));
        }

        static ShelfRow Of(long id, object?[] members) => new(id) { Elements = members, Lines = [.. members.Select(member => LineOf(member, 1))] };
    }

    private static async Task ExpectUntouchedAsync(string type, ShelfRow before, IEnumerable<string> indexes, Func<ShelfAccess, EngineDatabase, Task> write, ShelfRow? other = null)
    {
        var access = ShelfAccess.Of(type);

        foreach (var index in indexes)
        {
            var bytes = await NodeBytesAsync(access, [access.Index(index)], [before, other ?? Other], database => write(access, database));

            Assert.True(bytes == 0, $"The write retired {bytes} bytes of nodes of {index} over members of the type {type}.");
        }
    }

    // What the write retires with the indexes beside what it retires without any.
    private static async Task<long> NodeBytesAsync(ShelfAccess access, IReadOnlyList<ShelfIndex> indexes, IReadOnlyList<ShelfRow> shelves, Func<EngineDatabase, Task> write) =>
        await RetiredByAsync(access, indexes, shelves, write) - await RetiredByAsync(access, [], shelves, write);

    private static async Task<long> RetiredByAsync(ShelfAccess access, IReadOnlyList<ShelfIndex> indexes, IReadOnlyList<ShelfRow> shelves, Func<EngineDatabase, Task> write)
    {
        await using var database = await EngineMaster.OpenWithoutMaintenanceAsync(ShelfSchema.Compile(access, "Utf8", indexes));

        foreach (var shelf in shelves)
        {
            await access.InsertAsync(database, shelf);
        }

        database.DrainRetired();

        using var held = await HeldRead.StartAsync(database, () => database.Set("Shelf").Get(2L) is null ? null : 2L);
        await OwnThread.Run(() => write(database)).WaitAsync(Bound);
        var retired = database.Counters.Arena.RetiredBytes;
        await held.ReleaseAsync();

        return retired;
    }

    private static async Task UpdateAsync(EngineDatabase database, Action<LatticeUpdate> commands)
    {
        var update = database.Set("Shelf").CreateUpdate(1L);
        commands(update);
        await update.CommitAsync();
    }

    private static IEnumerable<string> AllOf(string type) => ShelfAccess.Of(type).Indexes.Select(index => index.Name);

    private static ShelfRow Spelled(object value) => new(1)
    {
        Elements = [value],
        Members = [value],
        Keyed = [(value, 1)],
        Values = [(1, value)],
        Lines = [LineOf(value, 1)],
        Box = [(1, LineOf(value, 1))],
    };

    private static ShelfRowLine LineOf(object? value, int number) => new(value, number, HasInner: true, Inner: value);
}
