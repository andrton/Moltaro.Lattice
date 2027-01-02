using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Sets;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Keys;

// A key of an index over the members of a collection is checked against the schema alone: a value is brought to the type of
// the member, or refused with the name of what it stands for, and null is taken exactly where the member, the indexed value
// or an owned value between the two can be null (docs/decisions/index-access.md).
public sealed class KeyOfMembersTests
{
    private static readonly LatticeSchema Shelves = ShelfAccess.Of("Int32").Compile("Utf8");

    [Fact]
    public void Values_are_brought_to_the_types_of_the_members_and_of_the_fields_beside_them()
    {
        var byNumber = Bound(CatalogSchema.Schema, "Product", "ByKindAndNumber", IndexKey.Equal("screw", 3L, 4));
        var byPrice = Bound(CatalogSchema.Schema, "Product", "ByPrice", IndexKey.Equal("EUR").Range(IndexBound.Inclusive(10), IndexBound.Exclusive(20L)));
        var byElement = Bound(Shelves, "Shelf", "ByElement", IndexKey.In<long>([1, 2]));

        Assert.Equal(
            [LatticeFieldTypeEnum.String, LatticeFieldTypeEnum.Int32, LatticeFieldTypeEnum.Decimal],
            Enumerable.Range(0, 3).Select(place => byNumber.ValueAt(place).Type));
        Assert.Equal(LatticeFieldTypeEnum.Decimal, byPrice.From!.Value.Held.Type);
        Assert.Equal(LatticeFieldTypeEnum.Decimal, byPrice.To!.Value.Held.Type);
        Assert.True(byElement.HasSet);
    }

    [Theory]
    [InlineData("ByBarcode", 0, "'Barcodes.Element'")]
    [InlineData("ByWord", 0, "'Words.Element'")]
    [InlineData("ByPrice", 0, "'Prices.Key'")]
    [InlineData("ByPrice", 1, "'Prices.Value'")]
    [InlineData("ByKindAndNumber", 1, "'Feature'")]
    public void Value_of_another_type_is_refused_by_the_name_of_what_it_stands_for(string index, int place, string name)
    {
        IndexKey[] keys = place == 0
            ? [IndexKey.Equal(Guid.Empty), IndexKey.In<Guid>([Guid.Empty]), IndexKey.All.Range(IndexBound.Inclusive(Guid.Empty), null)]
            : [IndexKey.Equal("a", Guid.Empty), IndexKey.Equal("a").ThenIn<Guid>([Guid.Empty]), IndexKey.Equal("a").Range(null, IndexBound.Inclusive(Guid.Empty))];

        foreach (var key in keys)
        {
            Assert.Contains(name, ExpectRefused(CatalogSchema.Schema, "Product", index, key), StringComparison.Ordinal);
        }
    }

    public static TheoryData<string, string> TakesNull => new()
    {
        { "ByElement", "a null member of a List" },
        { "ByMember", "a null member of a Set" },
        { "ByValue", "a null value of a Map" },
        { "ByRowAndLine", "a field that is null, and one that is not in a member that is" },
        { "ByLineAndNote", "a null field of the entity beside a member" },
        { "ByInner", "a member that can be absent, and an owned value inside it" },
        { "ByBox", "a null field of a member that is not null itself" },
    };

    [Theory]
    [MemberData(nameof(TakesNull))]
    public void Null_is_taken_for(string index, string what)
    {
        Assert.NotEmpty(what);

        IndexKey[] keys = index switch
        {
            "ByRowAndLine" => [IndexKey.Equal(7, (int?)null, 2), IndexKey.Equal(7, (int?)null, (int?)null), IndexKey.Equal(7, 3).ThenIn<int?>([1, null])],
            "ByLineAndNote" => [IndexKey.Equal<int, string?>(3, null), IndexKey.Equal<int?, string?>(null, null)],
            "ByInner" => [IndexKey.Equal<int?, int, int?>(null, 7, null), IndexKey.Equal(2, 7, (int?)null)],
            _ => [IndexKey.Equal<int?>(null), IndexKey.In<int?>([1, null])],
        };

        foreach (var key in keys)
        {
            Bound(Shelves, "Shelf", index, key);
        }
    }

    public static TheoryData<string, string, string> RefusesNull => new()
    {
        { "ByKeyed", "'Keyed.Key'", "the key of a Map" },
        { "ByKeyed", "'Keyed.Value'", "a value of a Map that cannot be null" },
        { "ByBox", "'Number'", "a field of a member, when only the collection and the owned value before it can be absent" },
        { "ByRowAndLine", "'Row'", "a field of the entity beside a member that can be null" },
    };

    [Theory]
    [MemberData(nameof(RefusesNull))]
    public void Null_is_refused_for(string index, string name, string what)
    {
        Assert.NotEmpty(what);

        IndexKey[] keys = name is "'Keyed.Key'" or "'Row'"
            ? [IndexKey.Equal<int?>(null), IndexKey.In<int?>([1, null])]
            : [IndexKey.Equal<int, int?>(1, null), IndexKey.Equal(1).ThenIn<int?>([1, null])];

        foreach (var key in keys)
        {
            Assert.Contains(name, ExpectRefused(Shelves, "Shelf", index, key), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Key_with_more_values_than_the_index_has_parts_or_a_range_after_the_last_is_refused()
    {
        ExpectRefused(CatalogSchema.Schema, "Product", "ByBarcode", IndexKey.Equal("a", "b"));
        ExpectRefused(CatalogSchema.Schema, "Product", "ByPrice", IndexKey.Equal("EUR", 10).Range(IndexBound.Inclusive(1), null));
    }

    // No such index is unique, so none serves a read of the one entity of a key.
    [Fact]
    public void Full_key_of_an_index_over_members_names_no_single_entity()
    {
        var refusal = Assert.Throws<ArgumentException>(() => IndexCriteria.PrepareUnique(IndexOf(CatalogSchema.Schema, "Product", "ByBarcode"), IndexKey.Equal("a")));

        Assert.Contains("the index is not unique", refusal.Message, StringComparison.Ordinal);
    }

    private static IndexKey Bound(LatticeSchema schema, string entityType, string index, IndexKey key) =>
        IndexCriteria.Prepare(IndexOf(schema, entityType, index), key);

    private static string ExpectRefused(LatticeSchema schema, string entityType, string index, IndexKey key) =>
        Assert.Throws<ArgumentException>(() => Bound(schema, entityType, index, key)).Message;

    private static LatticeIndex IndexOf(LatticeSchema schema, string entityType, string index)
    {
        Assert.True(schema.TryGetEntityType(entityType, out var type));
        Assert.True(type.TryGetIndex(index, out var found));

        return found;
    }
}
