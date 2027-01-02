using static Moltaro.Lattice.Tests.Schemas.SavedForm.HandWrittenForm;

namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Declaration;

// The saved form of a schema and its fingerprint hold the word after a collection: a loaded schema indexes the same members,
// and two that differ in a word alone are two schemas.
public sealed class SavedMemberPathTests
{
    public static TheoryData<string> Forms =>
    [
        "[ [9, 'Element'] ]", "[ [14, 'Element'] ]", "[ [7, 'Key'] ]", "[ [7, 'Value'] ]", "[ [7, 'Key'], [7, 'Value'] ]", "[ [7, 'Value'], [7, 'Key'] ]",
        "[ [10, 'Element', 1] ]", "[ [10, 'Element', 4, 1] ]", "[ [11, 'Value', 1] ]", "[ [2, 5, 'Element'] ]", "[ [3, 5, 'Element'] ]",
        "[ 20, [10, 'Element', 1], 5, [10, 'Element', 3] ]",
    ];

    [Theory]
    [MemberData(nameof(Forms))]
    public void Loaded_schema_has_the_path_the_member_and_the_fingerprint_of_the_saved_one(string fields)
    {
        var schema = MemberIndex.Compile(fields);
        var saved = Save(schema);
        var loaded = LatticeSchema.Load(new MemoryStream(saved));

        Assert.Equal(MemberIndex.PartsOf(schema).Select(Shown), MemberIndex.PartsOf(loaded).Select(Shown));
        Assert.Equal(schema.Fingerprint, loaded.Fingerprint);
        Assert.Equal(saved, Save(loaded));
    }

    [Fact]
    public void Each_form_of_a_path_gives_the_schema_a_fingerprint_of_its_own()
    {
        var fingerprints = Forms.Select(row => MemberIndex.Compile(row.Data).Fingerprint).Append(ValueSchema.Compile().Fingerprint).ToList();

        Assert.Equal(fingerprints.Count, fingerprints.Distinct().Count());
    }

    // The forms of the two schemas differ in the byte of the word alone.
    [Fact]
    public void Saved_word_that_names_nothing_or_does_not_fit_its_collection_is_refused_as_an_invalid_schema()
    {
        var ofKeys = Save(MemberIndex.Compile("[ [7, 'Key'] ]"));
        var ofValues = Save(MemberIndex.Compile("[ [7, 'Value'] ]"));
        var place = Assert.Single(Enumerable.Range(0, ofKeys.Length - 32), at => ofKeys[at] != ofValues[at]);

        foreach (var word in new byte[] { 0, 4, 255 })
        {
            ofKeys[place] = word;

            var refused = Assert.Throws<LatticeException>(() => LatticeSchema.Load(new MemoryStream(FitLengthAndDigest(ofKeys))));
            Assert.Equal(LatticeErrorEnum.InvalidSchema, refused.Error);
        }

        // A word of a List does not fit the Map it stands after.
        ofKeys[place] = 1;
        Assert.Contains("has the word", Assert.Throws<LatticeException>(() => LatticeSchema.Load(new MemoryStream(FitLengthAndDigest(ofKeys)))).Message, StringComparison.Ordinal);
    }

    private static string Shown(LatticeIndexPart part) =>
        $"{string.Join(".", part.Path.Select(field => field.Name))} at {part.Declaration.Type}, {(part.Declaration.IsNullable ? "nullable" : "never null")}";

    private static byte[] Save(LatticeSchema schema)
    {
        using var stream = new MemoryStream();
        schema.Save(stream);

        return stream.ToArray();
    }
}
