namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Declaration;

// What the schema language refuses of an index over the members of a collection, each with InvalidSchema and the index named.
public sealed class RefusedMemberPathTests
{
    [Theory]
    [InlineData("[ [9, 'Key'] ]")]
    [InlineData("[ [14, 'Value'] ]")]
    [InlineData("[ [7, 'Element'] ]")]
    [InlineData("[ [20, 'Element'] ]")]
    [InlineData("[ [2, 'Value', 1] ]")]
    [InlineData("[ [5, 'Key'] ]")]
    [InlineData("[ ['Element'] ]")]
    [InlineData("[ ['Element', 9] ]")]
    [InlineData("[ [9, 'Element', 'Element'] ]")]
    public void Word_that_does_not_fit_the_field_before_it_is_refused(string fields) => ExpectRefused(fields, "has the word");

    // The words are those of the declaration of a collection, in their spelling.
    [Theory]
    [InlineData("[ [9, 'element'] ]")]
    [InlineData("[ [9, 'Item'] ]")]
    [InlineData("[ [9, ''] ]")]
    public void Step_that_is_no_word_of_a_collection_is_refused(string fields) => ExpectRefused(fields, "has the step");

    [Theory]
    [InlineData("[ 'Element' ]")]
    [InlineData("[ [9, null] ]")]
    [InlineData("[ [9, ['Element']] ]")]
    public void Step_of_another_form_is_refused(string fields) => ExpectRefused(fields, "Fields");

    [Theory]
    [InlineData("[ [9] ]", "the List field 'Scores'")]
    [InlineData("[ 7 ]", "the Map field 'Options'")]
    [InlineData("[ [2, 5] ]", "the List field 'Home.Lines'")]
    [InlineData("[ [10, 'Element'] ]", "the Owned field 'Places.Element'")]
    [InlineData("[ [11, 'Value', 4] ]", "the Owned field 'Sites.Value.Location'")]
    [InlineData("[ [12, 'Element'] ]", "the List field 'Layers.Element'")]
    [InlineData("[ [18, 'Element'] ]", "the Binary field 'Blobs.Element'")]
    public void Path_that_ends_at_a_collection_an_owned_value_or_a_Binary_one_is_refused(string fields, string named) => ExpectRefused(fields, named);

    [Theory]
    [InlineData("[ [10, 1] ]", "through the List field 'Places'")]
    [InlineData("[ [2, 5, 1] ]", "through the List field 'Home.Lines'")]
    [InlineData("[ [9, 'Element', 1] ]", "through the Int32 field 'Scores.Element'")]
    [InlineData("[ [11, 'Key', 1] ]", "through the Int32 field 'Sites.Key'")]
    public void Path_through_a_collection_without_a_word_or_on_from_a_member_that_is_no_owned_value_is_refused(string fields, string named) => ExpectRefused(fields, named);

    [Theory]
    [InlineData("[ [10, 'Element', 5, 'Element'] ]", "through two collections, 'Places' and 'Places.Element.Lines'")]
    [InlineData("[ [11, 'Value', 5, 'Element'] ]", "through two collections, 'Sites' and 'Sites.Value.Lines'")]
    public void Path_through_two_collections_is_refused(string fields, string named) => ExpectRefused(fields, named);

    [Theory]
    [InlineData("[ [9, 'Element'], [14, 'Element'] ]", "of 'Scores' and of 'Aliases'")]
    [InlineData("[ [10, 'Element', 1], 20, [11, 'Value', 1] ]", "of 'Places' and of 'Sites'")]
    [InlineData("[ [2, 5, 'Element'], [3, 5, 'Element'] ]", "of 'Home.Lines' and of 'Work.Lines'")]
    public void Second_collection_in_another_part_or_the_same_field_by_another_path_is_refused(string fields, string named) => ExpectRefused(fields, named);

    [Theory]
    [InlineData("[ [9, 'Element'], [9, 'Element'] ]", "'Scores.Element' twice")]
    [InlineData("[ [7, 'Key'], 20, [7, 'Key'] ]", "'Options.Key' twice")]
    public void Member_named_by_two_parts_is_refused(string fields, string named) => ExpectRefused(fields, named);

    [Theory]
    [InlineData("[ [9, 'Element'] ]", "'Scores'")]
    [InlineData("[ 20, [2, 5, 'Element'] ]", "'Home.Lines'")]
    public void Unique_index_over_members_is_refused(string fields, string named)
    {
        ExpectRefused(fields, "cannot be unique", unique: true);
        ExpectRefused(fields, named, unique: true);
    }

    private static void ExpectRefused(string fields, string named, bool unique = false)
    {
        var refused = Descriptor.ExpectRefused(ValueSchema.Json, MemberIndex.Declared, MemberIndex.With(fields, unique));

        Assert.Contains($"User.{MemberIndex.Name}", refused.Message, StringComparison.Ordinal);
        Assert.Contains(named, refused.Message, StringComparison.Ordinal);
    }
}
