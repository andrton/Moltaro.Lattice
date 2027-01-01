using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Search;

// Texts as members at the lengths where an entry of an index stops holding the text itself, above 64 bytes, where a step stops
// comparing it as bytes at once, above 256, and where it lies in several chunks. Two members and two entities can hold one
// long text, and it stays found for as long as one of them does.
public sealed class LongTextMembersTests
{
    public static TheoryData<string, string, int> Cases => new MatrixTheoryData<string, string, int>(["Exact", "Folded", "Region"], ["Utf8", "Utf16"], [32, 64, 65, 128, 256, 257, 70_000]);

    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(Cases))]
    public async Task Text_held_by_two_members_and_two_entities_is_found_until_the_last_of_them_goes(string type, string encoding, int length)
    {
        await using var database = await TestDatabases.OpenMasterAsync(ShelfAccess.Of(type).Compile(encoding));
        var shelves = database.Set<Shelf<string, string>>();
        var shared = new string('m', length);
        var greater = new string('m', length - 1) + 'n';

        await shelves.InsertAsync(new Shelf<string, string> { Id = 1, Elements = [shared, greater], Lines = [LineOf(shared, 1), LineOf(shared, 2)] });
        await shelves.InsertAsync(new Shelf<string, string> { Id = 2, Elements = [shared], Members = [shared], Keyed = new() { [shared] = 1 }, Lines = [LineOf(shared, 3)] });

        ExpectFound("ByElement", IndexKey.Equal(shared), [1, 2]);
        ExpectFound("ByElement", IndexKey.Equal(greater), [1]);
        ExpectFound("ByElement", IndexKey.Equal(new string('m', length - 1)), []);
        ExpectFound("ByElement", IndexKey.All.Range(IndexBound.Exclusive(shared), IndexBound.Inclusive(greater)), [1]);
        ExpectFound("ByLineAndNote", IndexKey.Equal(shared), [1, 2]);
        ExpectFound("ByRowAndLine", IndexKey.Equal(0, shared, 2), [1]);
        ExpectFound("ByMember", IndexKey.Equal(shared), [2]);
        ExpectFound("ByKeyed", IndexKey.Equal(shared, 1), [2]);

        // One of the two entities goes.
        await shelves.DeleteAsync(2L);
        ExpectFound("ByElement", IndexKey.Equal(shared), [1]);
        ExpectFound("ByLineAndNote", IndexKey.Equal(shared), [1]);
        ExpectFound("ByMember", IndexKey.Equal(shared), []);

        // One of the two members goes, and then the other.
        await shelves.ReplaceAsync(new Shelf<string, string> { Id = 1, Elements = [greater], Lines = [LineOf(shared, 2)] });
        ExpectFound("ByLineAndNote", IndexKey.Equal(shared), [1]);
        ExpectFound("ByRowAndLine", IndexKey.Equal(0, shared, 1), []);
        ExpectFound("ByElement", IndexKey.Equal(shared), []);

        await shelves.ReplaceAsync(new Shelf<string, string> { Id = 1, Elements = [greater] });
        ExpectFound("ByLineAndNote", IndexKey.Equal(shared), []);
        ExpectFound("ByElement", IndexKey.Equal(greater), [1]);

        void ExpectFound(string index, IndexKey key, long[] ids) =>
            Assert.Equal(ids, shelves.Index(index).Find(key).Select(shelf => shelf.Id).Order());
    }

    private static ShelfLine<string> LineOf(string value, int number) => new() { Value = value, Number = number };
}
