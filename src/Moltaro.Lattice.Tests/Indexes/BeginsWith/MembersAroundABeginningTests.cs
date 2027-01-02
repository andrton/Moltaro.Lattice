using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;
using Moltaro.Lattice.TestSupport.Text;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith;

// The same for the members of a collection (FieldsAroundABeginningTests): a shelf has several of the texts that stand beside
// each beginning, so that it matches by none, by one and by several of them.
public sealed class MembersAroundABeginningTests
{
    // A text of a dictionary is read as any other once it is found, and the text of an encoding in every place alike.
    public static TheoryData<string, string, string> Places =>
    [
        .. new MatrixTheoryData<string, string, string>(["Exact", "Folded"], ["Utf8"], ["ByElement", "ByMember", "ByRowAndLine", "ByInner", "ByLineAndNote"]),
        ("Exact", "Utf16", "ByElement"),
        ("Folded", "Utf16", "ByElement"),
        ("Region", "Utf8", "ByElement"),
    ];

    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [MemberData(nameof(Places))]
    public async Task Search_and_a_condition_by_the_beginning_of_a_member_find_what_the_model_does(string member, string encoding, string name)
    {
        var access = ShelfAccess.Of(member);
        var index = Of(access.Index(name));
        object?[] before = name switch
        {
            "ByRowAndLine" => [0],
            "ByInner" => [0, 0],
            _ => [],
        };
        var (shelves, random) = (ShelvesOf(name), new Random(1));
        await using var database = await TestDatabases.OpenMasterAsync(access.Compile(encoding));

        foreach (var shelf in shelves)
        {
            await access.InsertAsync(database, shelf);
        }

        var all = new ShelfSearch(access.Index("ByRow"), EverySearchMaker.Whole(access.Index("ByRow").Index));

        foreach (var beginning in BeginningTexts.Beginnings)
        {
            var search = new ShelfSearch(index, new EverySearch(index.Index, before, null, [], null, null, beginning));

            ShelfAnswer.Expect(database, $"{member}, {encoding}", access, shelves, search, random);
            ShelfAnswer.Expect(database, $"{member}, {encoding}", access, shelves, all, random, search);
        }
    }

    private static ShelfIndex Of(ShelfIndex index) =>
        index with { Index = new EveryIndex(index.Name, [.. index.Index.Fields.Select(BeginningTexts.Of)], Unique: false) };

    // Three texts for most, two that lie beside each other in the index and one that lies elsewhere; a null beside some, a null
    // alone, no member at all, and some texts beside another value before them. A large text stands beside a short one.
    private static List<ShelfRow> ShelvesOf(string index)
    {
        var texts = BeginningTexts.Texts;
        List<(int Row, string?[] Texts)> shelves =
        [
            .. Enumerable.Range(0, texts.Count).Select(place =>
                (0, new[] { texts[place], texts[(place + 1) % texts.Count], place % 7 == 0 ? null : texts[(place + 50) % texts.Count] })),
            .. BeginningTexts.LargeTexts.Select(text => (0, new[] { "a", text })),
            .. texts.Take(20).Select(text => (1, new[] { text })),
            (0, [null]),
            (0, []),
        ];

        return [.. shelves.Select((shelf, place) => Shelf(place, shelf.Row, shelf.Texts))];

        ShelfRow Shelf(int id, int row, string?[] held) => index switch
        {
            "ByElement" => new ShelfRow(id) { Row = row, Elements = held },
            "ByMember" => new ShelfRow(id) { Row = row, Members = [.. held.DistinctBy(text => text is null ? null : CaseRule.ToUpper(text))] },
            _ => new ShelfRow(id) { Row = row, Note = "a", Lines = [.. held.Select(text => new ShelfRowLine(text, 0, HasInner: true, text))] },
        };
    }
}
