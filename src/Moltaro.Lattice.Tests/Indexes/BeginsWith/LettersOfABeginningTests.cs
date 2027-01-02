using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;
using Moltaro.Lattice.TestSupport.Text;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith;

// A text begins with another one when its first characters are equal to it, one by one, by the comparison of the field
// (IndexKey.StartsWith): the same letters are equal as in a search for the whole text, whatever bytes they take.
public sealed class LettersOfABeginningTests
{
    public static TheoryData<string> Encodings => ["Utf8", "Utf16"];

    // The stored texts, a beginning and those that begin with it, without case.
    public static TheoryData<string[], string, string[]> WithoutCase => new()
    {
        { ["straße", "STRASSE", "strasse"], "STRASSE", ["STRASSE", "strasse"] },
        { ["straße", "STRASSE", "strasse"], "STRAß", ["straße"] },
        { ["straße", "STRASSE", "strasse"], "STRA", ["straße", "STRASSE", "strasse"] },

        // The dotless i is equal to I and so to i, and the long s to S. Neither is as long in UTF-8 as its other forms.
        { ["Istanbul", "istanbul", "ıstanbul", "İstanbul"], "ı", ["Istanbul", "istanbul", "ıstanbul"] },
        { ["Istanbul", "istanbul", "ıstanbul", "İstanbul"], "I", ["Istanbul", "istanbul", "ıstanbul"] },
        { ["Istanbul", "istanbul", "ıstanbul", "İstanbul"], "İ", ["İstanbul"] },
        { ["steel", "STEEL", "ſteel"], "ſTE", ["steel", "STEEL", "ſteel"] },

        // The Kelvin sign has no other case by the simple mapping, and so is no K.
        { ["kelvin", "KELVIN", "\u212Aelvin"], "k", ["kelvin", "KELVIN"] },
        { ["kelvin", "KELVIN", "\u212Aelvin"], "\u212A", ["\u212Aelvin"] },

        // A beginning that takes more bytes than the whole text it is equal to.
        { ["I", "i", "II", "ii", "iii"], "ıı", ["II", "ii", "iii"] },
        { ["\u023A", "\u2C65", "\u023Ab"], "\u2C65", ["\u023A", "\u2C65", "\u023Ab"] },
        { ["iiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiii", "x"], "ıııııııııııııııııııııııııııııııııııııııı", ["iiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiii"] },

        // A letter and the mark after it are two characters, and none of them is the one letter.
        { ["e\u0301t", "\u00E9t", "et"], "e", ["e\u0301t", "et"] },
        { ["e\u0301t", "\u00E9t", "et"], "\u00C9", ["\u00E9t"] },
    };

    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [MemberData(nameof(WithoutCase))]
    public async Task Beginning_without_case_is_compared_character_by_character(string[] stored, string beginning, string[] expected)
    {
        foreach (var encoding in new[] { "Utf8", "Utf16" })
        {
            await using var database = await OpenAsync(encoding, stored);

            ExpectFound(database, "ByFolded", beginning, expected);
        }
    }

    // What lies between the beginning and its end has no greatest text: after a come the texts of the greatest characters too.
    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [MemberData(nameof(Encodings))]
    public async Task Text_that_goes_on_with_the_greatest_characters_is_found_in_both_directions(string encoding)
    {
        // In the order of their UTF-16 code units, in which a character beyond U+FFFF comes before U+E000.
        string[] inOrder = ["a", "ab", "a\U0001F600", "a\U0010FFFF", "a\U0010FFFF\U0010FFFF", "a\uE000", "a\uFFFD", "a\uFFFF", "a\uFFFF\uFFFF"];
        await using var database = await OpenAsync(encoding, ["\uFFFF", "b", .. inOrder, "", "\U0010FFFF"]);

        foreach (var name in new[] { "ByExact", "ByFolded" })
        {
            var index = database.Set<EveryEntity<long>>().Index(name);

            Assert.Equal(inOrder, index.Find(IndexKey.StartsWith("a")).Select(entity => entity.Exact));
            Assert.Equal(inOrder.Reverse(), index.Find(IndexKey.StartsWith("a"), new LatticeFindOptions { Reverse = true }).Items.Select(entity => entity.Exact));
            Assert.Equal(inOrder.Length, index.Count(IndexKey.StartsWith("a")));
        }

        ExpectFound(database, "ByExact", "a\uFFFF", ["a\uFFFF", "a\uFFFF\uFFFF"]);
        ExpectFound(database, "ByExact", "a\U0010FFFF", ["a\U0010FFFF", "a\U0010FFFF\U0010FFFF"]);
        ExpectFound(database, "ByFolded", "\uFFFF", ["\uFFFF"]);
        ExpectFound(database, "ByFolded", "\U0010FFFF", ["\U0010FFFF"]);
    }

    // Each text is one character that has another case, or is the other case of one, before an x.
    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [MemberData(nameof(Encodings))]
    public async Task Every_letter_begins_the_texts_whose_first_letter_is_equal_to_it_without_case(string encoding)
    {
        string[] letters = [.. CaseRule.UppercaseMappings.SelectMany(mapping => new[] { mapping.Key, mapping.Value }).Distinct().Select(char.ConvertFromUtf32)];
        var equal = letters.ToLookup(CaseRule.ToUpper);
        await using var database = await OpenAsync(encoding, [.. letters.Select(letter => letter + "x")]);

        foreach (var letter in letters)
        {
            string[] expected = [.. equal[CaseRule.ToUpper(letter)].Select(other => other + "x")];

            ExpectFound(database, "ByFolded", letter, expected);
            ExpectFound(database, "ByFolded", letter + "X", expected);
        }
    }

    private static void ExpectFound(ILatticeDatabase database, string index, string beginning, string[] expected)
    {
        var entities = database.Set<EveryEntity<long>>().Index(index);
        var found = entities.Find(IndexKey.StartsWith(beginning)).Select(entity => entity.Exact!).ToList();

        Assert.True(expected.Order(StringComparer.Ordinal).SequenceEqual(found.Order(StringComparer.Ordinal)),
            $"{index} begins with '{beginning}': found [{string.Join(", ", found)}], not [{string.Join(", ", expected)}].");
        Assert.Equal(expected.Length, entities.Count(IndexKey.StartsWith(beginning)));
    }

    private static async Task<ILatticeDatabase> OpenAsync(string encoding, string[] texts)
    {
        EveryIndex[] indexes = [.. new[] { "Exact", "Folded" }.Select(name => new EveryIndex($"By{name}", [EveryField.All.Single(field => field.Name == name)], Unique: false))];
        var database = await TestDatabases.OpenMasterAsync(EverySchema.Compile<long>("Int64", encoding, indexes));
        var batch = database.CreateWriteBatch();

        foreach (var (place, text) in texts.Index())
        {
            batch.Insert(new EveryEntity<long> { Id = place, Exact = text, Folded = text, Label = "" });
        }

        await batch.CommitAsync();
        return database;
    }
}
