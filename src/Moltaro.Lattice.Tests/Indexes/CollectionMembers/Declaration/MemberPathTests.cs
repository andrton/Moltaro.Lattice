namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Declaration;

// A part of an index goes through a collection by a word after its field: "Element" for a List or a Set, "Key" or "Value" for
// a Map. From an element and a value the path goes on through an owned value. The part says what it ends at in Declaration; its
// Path holds the fields on the way and not the word.
public sealed class MemberPathTests
{
    [Theory]
    [InlineData("Scores", "[ [9, 'Element'] ]", LatticeFieldTypeEnum.Int32)]
    [InlineData("Aliases", "[ [14, 'Element'] ]", LatticeFieldTypeEnum.String)]
    [InlineData("Teams", "[ [17, 'Element'] ]", LatticeFieldTypeEnum.Reference)]
    [InlineData("Paints", "[ [15, 'Element'] ]", LatticeFieldTypeEnum.Enum)]
    public void Part_over_a_List_or_a_Set_has_the_declaration_of_its_element(string field, string fields, LatticeFieldTypeEnum type)
    {
        var schema = MemberIndex.Compile(fields);
        var collection = ValueSchema.Field(schema, field);
        var part = Assert.Single(MemberIndex.PartsOf(schema));

        Assert.Equal([collection], part.Path);
        Assert.Same(collection, part.Field);
        Assert.Same(collection.Declaration.Element, part.Declaration);
        Assert.Equal(type, part.Declaration.Type);
    }

    [Fact]
    public void Key_and_value_of_one_Map_have_one_path_and_are_two_parts()
    {
        var schema = MemberIndex.Compile("[ [16, 'Key'], [16, 'Value'] ]");
        var counts = ValueSchema.Field(schema, "PaintCounts");
        var parts = MemberIndex.PartsOf(schema);

        Assert.Equal(2, parts.Count);
        Assert.All(parts, part => Assert.Equal([counts], part.Path));
        Assert.Same(counts.Declaration.Key, parts[0].Declaration);
        Assert.Same(counts.Declaration.Value, parts[1].Declaration);
    }

    [Fact]
    public void Path_goes_on_from_an_element_and_from_a_value_through_owned_values()
    {
        var schema = MemberIndex.Compile("[ [10, 'Element', 1], [10, 'Element', 4, 2] ]");
        var ofSites = MemberIndex.Compile("[ [11, 'Key'], [11, 'Value', 2] ]");

        Assert.Equal(["Places.City", "Places.Location.Lon"], MemberIndex.PartsOf(schema).Select(Spelled));
        Assert.Equal(["Sites", "Sites.Street"], MemberIndex.PartsOf(ofSites).Select(Spelled));
        Assert.All(MemberIndex.PartsOf(schema), part => Assert.Same(part.Field.Declaration, part.Declaration));
    }

    [Fact]
    public void Collection_may_lie_inside_an_owned_value()
    {
        var schema = MemberIndex.Compile("[ [2, 5, 'Element'] ]");
        var part = Assert.Single(MemberIndex.PartsOf(schema));

        Assert.Equal("Home.Lines", Spelled(part));
        Assert.Same(part.Field.Declaration.Element, part.Declaration);
    }

    // Home and Work are of one owned type, so their Lines are one field of it.
    [Fact]
    public void Collections_of_two_owned_values_of_one_type_are_told_apart_by_the_path()
    {
        var ofHome = MemberIndex.Compile("[ [2, 5, 'Element'] ]");
        var ofWork = MemberIndex.Compile("[ [3, 5, 'Element'] ]");

        Assert.Equal("Home.Lines", Spelled(Assert.Single(MemberIndex.PartsOf(ofHome))));
        Assert.Equal("Work.Lines", Spelled(Assert.Single(MemberIndex.PartsOf(ofWork))));
        Assert.NotEqual(ofHome.Fingerprint, ofWork.Fingerprint);
    }

    [Fact]
    public void Fields_of_the_entity_stand_before_between_and_after_those_of_a_member()
    {
        var schema = MemberIndex.Compile("[ 20, [10, 'Element', 1], [3, 1], [10, 'Element', 3], 5 ]");

        Assert.Equal(["Login", "Places.City", "Work.City", "Places.Floor", "Manager"], MemberIndex.PartsOf(schema).Select(Spelled));
    }

    [Fact]
    public void Part_that_goes_through_no_collection_has_the_declaration_of_its_field()
    {
        var schema = ValueSchema.Compile();
        var parts = ValueSchema.User(schema).Indexes.SelectMany(index => index.Parts).ToList();

        Assert.Equal(4, parts.Count);
        Assert.All(parts, part => Assert.Same(part.Field.Declaration, part.Declaration));
    }

    private static string Spelled(LatticeIndexPart part) => string.Join(".", part.Path.Select(field => field.Name));
}
